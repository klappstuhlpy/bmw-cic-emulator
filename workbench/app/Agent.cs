using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Workbench;

public record Settings(string Distro = "Ubuntu", string Unit = "car", string Profile = "f13-us", bool Apps = false, string RunDir = "",
    Dictionary<string, string>? Logs = null, Dictionary<string, string>? Tasks = null);

/// <summary>The WSL side: started through wsl.exe, ends when our end of its stdin closes.</summary>
public sealed class Agent : IDisposable
{
    private readonly Process _process;
    private readonly HttpClient _http;
    private readonly StringBuilder _errors = new();

    public Settings Settings { get; }
    public bool Alive => !_disposed && !_process.HasExited;     // the window's loops still ask after Dispose
    private bool _disposed;
    public string Var { get; private init; } = "";   // "" = the home folder, ~/cic-var
    public string Errors { get { lock (_errors) return _errors.ToString().Trim(); } }

    private Agent(Process process, Settings settings)
    {
        _process = process;
        Settings = settings;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(200) };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_errors) _errors.AppendLine(e.Data); };
        process.BeginErrorReadLine();
    }

    public static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "workbench", "agent", "run.sh"))) return d.FullName;
        throw new InvalidOperationException("workbench/agent/run.sh not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The agent of one unit; without a name, of the unit in local.json.</summary>
    public static async Task<Agent> Start(string? unit = null, string? profile = null, string var = "")
    {
        var root = Root();
        var file = Path.Combine(root, "workbench", "local.json");
        var s = File.Exists(file)
            ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
            : new Settings();
        if (unit != null) s = s with { Unit = unit, Profile = profile ?? s.Profile };
        var start = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-d", s.Distro, "--cd", root, "--exec", "env", var == "" ? "CIC_VAR=" : "CIC_VAR=" + var, "bash", "workbench/agent/run.sh", "--unit", s.Unit, "--profile", s.Profile })
            start.ArgumentList.Add(a);
        if (s.Apps) start.ArgumentList.Add("--apps");
        if (s.RunDir != "") { start.ArgumentList.Add("--run-dir"); start.ArgumentList.Add(s.RunDir); }

        foreach (var (name, path) in s.Logs ?? [])
        {
            start.ArgumentList.Add("--log");
            start.ArgumentList.Add($"{name}={path}");
        }

        foreach (var (name, command) in s.Tasks ?? [])
        {
            start.ArgumentList.Add("--task");
            start.ArgumentList.Add($"{name}={command}");
        }

        var agent = new Agent(Process.Start(start)!, s) { Var = var };
        string? line;
        try { line = await agent._process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException) { agent.Dispose(); throw; }          // not left running
        if (line == null || !line.StartsWith('{'))
        {
            await Task.Delay(500);      // let stderr arrive
            var why = $"the agent did not start.\n{line}\n{agent.Errors}";
            agent.Dispose();
            throw new InvalidOperationException(why);
        }
        using var hello = JsonDocument.Parse(line);
        agent._http.BaseAddress = new Uri($"http://127.0.0.1:{hello.RootElement.GetProperty("port").GetInt32()}");
        agent._http.DefaultRequestHeaders.Add("X-Token", hello.RootElement.GetProperty("token").GetString());
        return agent;
    }

    private static async Task<HttpResponseMessage> Check(HttpResponseMessage r)
    {
        if (r.IsSuccessStatusCode) return r;
        var text = await r.Content.ReadAsStringAsync();
        try { text = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString()!; }
        catch (Exception e) when (e is JsonException or KeyNotFoundException) { }
        throw new HttpRequestException(text, null, r.StatusCode);
    }

    public async Task<byte[]> Screen() => await (await Check(await _http.GetAsync("/screen"))).Content.ReadAsByteArrayAsync();

    /// <summary>The car's boot picture (PNG) from the profile's imported flash; an error when there is none.</summary>
    public async Task<byte[]> Splash() => await (await Check(await _http.GetAsync("/splash"))).Content.ReadAsByteArrayAsync();

    public async Task<JsonElement> Status() =>
        JsonDocument.Parse(await (await Check(await _http.GetAsync("/status"))).Content.ReadAsStringAsync()).RootElement;

    public async Task<JsonElement> Units() =>
        JsonDocument.Parse(await (await Check(await _http.GetAsync("/units"))).Content.ReadAsStringAsync()).RootElement.GetProperty("units");

    public async Task<JsonElement> Logs(Dictionary<string, long> offsets) =>
        JsonDocument.Parse(await Post("/logs", new { offsets })).RootElement.GetProperty("sources");

    public async Task<string> Post(string path, object? body = null)
    {
        // buffered content with a length: the agent reads Content-Length bytes
        var content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json");
        using var r = await Check(await _http.PostAsync(path, content));
        return await r.Content.ReadAsStringAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _process.StandardInput.Close(); _process.WaitForExit(3000); }
        catch (Exception e) when (e is InvalidOperationException or IOException) { }
        _http.Dispose();
        _process.Dispose();
    }
}
