using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Workbench;

/// <summary>Hands a USB device of this PC to the emulator in WSL (usbipd-win) and gives it back.
/// Only validated bus ids and vid:pid ever reach a command line.</summary>
public static partial class Usb
{
    public sealed record Device(string BusId, string Id, string Name, string InstanceId, bool Shared, bool Attached);

    [GeneratedRegex(@"^[0-9]{1,3}-[0-9]{1,3}(\.[0-9]{1,3})*\z")] private static partial Regex BusIdShape();
    [GeneratedRegex(@"^[0-9a-f]{4}:[0-9a-f]{4}\z")] private static partial Regex IdShape();
    [GeneratedRegex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase)] private static partial Regex VidPid();
    [GeneratedRegex(@"[\\&](?:Dev)?Class_([0-9a-f]{2})", RegexOptions.IgnoreCase)] private static partial Regex UsbClass();

    private static string Exe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbipd-win", "usbipd.exe");

    /// <summary>The plugged-in devices out of `usbipd state` (JSON, unlike `list` not translated).</summary>
    public static List<Device> Parse(string state)
    {
        var devices = new List<Device>();
        foreach (var d in JsonDocument.Parse(state).RootElement.GetProperty("Devices").EnumerateArray())
        {
            string? Text(string name) => d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var (bus, instance) = (Text("BusId"), Text("InstanceId") ?? "");
            var m = VidPid().Match(instance);
            if (bus == null || !BusIdShape().IsMatch(bus) || !m.Success) continue;      // not plugged in, or nothing we could name safely
            devices.Add(new(bus, $"{m.Groups[1].Value}:{m.Groups[2].Value}".ToLowerInvariant(), Text("Description") ?? "USB device", instance,
                Text("PersistedGuid") != null, Text("ClientIPAddress") != null));
        }
        return devices;
    }

    public const string StorageWarning = "This is a storage device. Close its files first. Windows loses the drive until you return it, and the emulated CIC can write to it.";

    /// <summary>Whether the device is (also) a drive: allowed, but the user is warned.</summary>
    public static bool IsStorage(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Any(l => l is "DiskDrive" or "CDROM" || UsbClass().Matches(l).Any(m => m.Groups[1].Value == "08"));

    /// <summary>Why a device must stay in Windows, or null.  Lines: the PnP class and compatible ids of the device and everything below it.</summary>
    public static string? Refusal(IEnumerable<string> lines)
    {
        var known = false;
        foreach (var line in lines.Select(l => l.Trim()))
        {
            if (line is "Keyboard" or "Mouse" or "HIDClass") return "it is (also) a keyboard, mouse or other input device";
            if (line is "DiskDrive" or "CDROM") known = true;
            foreach (Match m in UsbClass().Matches(line))
                switch (m.Groups[1].Value.ToLowerInvariant())
                {
                    case "03": return "it is (also) a keyboard, mouse or other input device";
                    case "09": return "it is a hub";
                    case "00": break;
                    default: known = true; break;
                }
        }
        // a device bound earlier with --force shows Windows nothing below it
        return known ? null : "Windows cannot tell what kind of device it is (if it is already shared: \"Return to Windows\" first)";
    }

    private static async Task<string> Output(string exe, IEnumerable<string> args, Dictionary<string, string>? env = null)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? []) start.Environment[k] = v;
        using var p = Process.Start(start)!;
        var (output, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
        if (p.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)}: {(await error).Trim()}");
        return await output;
    }

    public static async Task<List<Device>> List() => Parse(await Output(Exe, ["state"]));

    public static async Task<(string? Refusal, bool Storage)> Check(Device d)
    {
        const string script = """
            $todo = @($env:CIC_DEVICE)
            while ($todo) {
                $i, $todo = $todo
                (Get-PnpDevice -InstanceId $i -ErrorAction SilentlyContinue).Class
                foreach ($p in Get-PnpDeviceProperty -InstanceId $i -KeyName DEVPKEY_Device_CompatibleIds, DEVPKEY_Device_Children -ErrorAction SilentlyContinue) {
                    if ($p.KeyName -like '*Children') { $todo = @($todo) + @($p.Data) | Where-Object { $_ } } else { $p.Data }
                }
            }
            """;
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var lines = await Output(powershell, ["-NoProfile", "-NonInteractive", "-Command", script], new() { ["CIC_DEVICE"] = d.InstanceId });
        return (Refusal(lines.Split('\n')), IsStorage(lines.Split('\n')));
    }

    /// <summary>bind and unbind need an administrator: Windows asks (UAC).</summary>
    private static async Task Elevated(string verb, string busId)
    {
        if (!BusIdShape().IsMatch(busId)) throw new InvalidOperationException("bad bus id");
        var force = verb == "bind" ? " --force" : "";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Exe, $"{verb}{force} --busid {busId}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException($"usbipd {verb} failed ({p.ExitCode})");
        }
        catch (Win32Exception e) { throw new InvalidOperationException($"usbipd {verb} not run: {e.Message}"); }
    }

    /// <summary>Lets the WSL user (group plugdev) open the device.  Runs as root in WSL; no password there.</summary>
    private static Task Udev(string distro, string id)
    {
        if (!IdShape().IsMatch(id)) throw new InvalidOperationException("bad vid:pid");
        var (vid, pid) = (id[..4], id[5..]);
        var rule = $"SUBSYSTEM==\"usb\", ATTR{{idVendor}}==\"{vid}\", ATTR{{idProduct}}==\"{pid}\", MODE=\"0660\", GROUP=\"plugdev\"";
        var file = $"/etc/udev/rules.d/99-cic-usb-{vid}-{pid}.rules";
        return Output(Path.Combine(Environment.SystemDirectory, "wsl.exe"),
            ["-d", distro, "-u", "root", "--exec", "sh", "-c", $"echo '{rule}' > {file} && udevadm control --reload"]);
    }

    private static readonly Dictionary<string, Process> Loops = [];      // bus id -> our `attach --auto-attach`

    public static async Task Attach(Device d, string distro)
    {
        if (!d.Shared) await Elevated("bind", d.BusId);
        await Udev(distro, d.Id);
        // --auto-attach stays running and reattaches after a replug; it outlives the app like the emulator does
        var start = new ProcessStartInfo(Exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "attach", "--wsl", "--busid", d.BusId, "--auto-attach" }) start.ArgumentList.Add(a);
        var loop = Loops[d.BusId] = Process.Start(start)!;
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(1000);
            if ((await List()).Any(x => x.BusId == d.BusId && x.Attached)) return;
            if (loop.HasExited) break;
        }
        Stop(d.BusId);
        throw new InvalidOperationException("usbipd did not attach the device (is WSL running?)");
    }

    // ponytail: a loop left by an earlier run of the app is not found; unbind leaves it with nothing to attach
    private static void Stop(string busId)
    {
        if (!Loops.Remove(busId, out var loop)) return;
        if (!loop.HasExited) loop.Kill(true);
        loop.Dispose();
    }

    /// <summary>Back to Windows: detach, then unbind (a forced bind keeps Windows' driver off until then).</summary>
    public static async Task Return(Device d)
    {
        Stop(d.BusId);
        if (d.Attached) await Output(Exe, ["detach", "--busid", d.BusId]);
        await Elevated("unbind", d.BusId);
    }

    public static bool SelfTest()
    {
        var devices = Parse("""
            {"Devices":[
              {"BusId":"1-9","InstanceId":"USB\\VID_0BDA&PID_C820\\1","Description":"BT","PersistedGuid":"x","ClientIPAddress":"1.2.3.4"},
              {"BusId":"2-1.3","InstanceId":"USB\\VID_0416&PID_7372\\1","Description":"K","PersistedGuid":null,"ClientIPAddress":null},
              {"BusId":"1-1 & calc","InstanceId":"USB\\VID_0416&PID_7372\\1"},
              {"BusId":null,"InstanceId":"USB\\VID_0416&PID_7372\\1","PersistedGuid":"y"}]}
            """);
        return devices.Count == 2 && devices[0] is { Id: "0bda:c820", Shared: true, Attached: true } && devices[1] is { BusId: "2-1.3", Shared: false, Attached: false }
            && !BusIdShape().IsMatch("1-1\n") && !IdShape().IsMatch("0bda:c820;rm") && IdShape().IsMatch("0bda:c820")
            && Refusal(["USB", @"USB\DevClass_00&SubClass_00", @"USB\COMPOSITE", "Bluetooth", @"USB\Class_e0&SubClass_01"]) == null
            && Refusal(["USB", @"USB\COMPOSITE", "USBDevice", @"USB\Class_ff", "HIDClass"]) != null
            && Refusal([@"USB\Class_e0", @"USB\Class_03&SubClass_01"]) != null
            && Refusal([@"USB\Class_08&SubClass_06"]) == null && IsStorage([@"USB\Class_08&SubClass_06"]) && !IsStorage(["USB", @"USB\Class_ff"])
            && Refusal([@"USB\DevClass_09&SubClass_00"]) != null
            && Refusal(["USB", @"USB\DevClass_00", @"USB\COMPOSITE"]) != null;
    }
}
