using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace Workbench;

/// <summary>The unit's files. A window of its own, so the CIC keeps its shape and its keyboard.</summary>
public partial class FilesWindow : Window
{
    private record Item(string Name, bool Dir, long Size)
    {
        public string Shown => Dir ? Name + "/" : $"{Name}    {Size:N0} B";
    }

    private readonly Agent _agent;
    private string _dir = "/mnt/hbdebug";
    private string? _file;              // the file in the editor
    private byte[] _data = [];
    private string? _text;              // its text as loaded; null for a binary file

    public FilesWindow(Agent agent)
    {
        InitializeComponent();
        _agent = agent;
        Loaded += async (_, _) => await List(_dir);
        Closing += (_, e) => e.Cancel = !MayDiscard();
    }

    private static string Join(string dir, string name) => dir.TrimEnd('/') + "/" + name;

    private bool Changed => _file != null && _text != null && Editor.Text.ReplaceLineEndings("\n") != _text.ReplaceLineEndings("\n");

    private bool MayDiscard() => !Changed || MessageBox.Show(this, $"Drop your unsaved changes to {_file}?", Title,
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>One request; when the agent asks for confirmation (428), asks and repeats it with confirm.</summary>
    private async Task<JsonElement?> Ask(string op, string path, string? data = null)
    {
        Message.Text = "…";
        for (var confirm = false; ; confirm = true)
        {
            try
            {
                var reply = await _agent.Post("/files/" + op, new { path, data, confirm });
                Message.Text = "";
                return JsonDocument.Parse(reply).RootElement;
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.PreconditionRequired && !confirm)
            {
                if (MessageBox.Show(this, e.Message + "\n\nA copy of the old file is kept.", Title, MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) { Message.Text = "cancelled"; return null; }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { Message.Text = e.Message; return null; }
        }
    }

    private async Task List(string dir)
    {
        if (await Ask("list", dir) is not { } r) return;
        _dir = dir;
        PathBox.Text = dir;
        Entries.ItemsSource = r.GetProperty("entries").EnumerateArray()
            .Select(e => new Item(e.GetProperty("name").GetString()!, e.GetProperty("dir").GetBoolean(), e.GetProperty("size").GetInt64())).ToList();
        if (Entries.Items.Count == 0) Message.Text = "empty, or no such directory";
    }

    private async Task Open(string path)
    {
        if (!MayDiscard()) return;
        Clear();
        if (await Ask("read", path) is not { } r) return;
        _file = path;
        _data = Convert.FromBase64String(r.GetProperty("data").GetString()!);
        _text = r.GetProperty("text").GetString();
        Editor.Text = _text ?? $"(binary file, {_data.Length:N0} bytes: download or delete)";
        Editor.IsReadOnly = _text == null;
        SaveButton.IsEnabled = _text != null;
        DownloadButton.IsEnabled = DeleteButton.IsEnabled = true;
        Message.Text = path;
    }

    private void Clear()
    {
        _file = _text = null;
        Editor.Text = "";
        Editor.IsReadOnly = true;
        SaveButton.IsEnabled = DownloadButton.IsEnabled = DeleteButton.IsEnabled = false;
    }

    private async Task OpenSelected()
    {
        if (Entries.SelectedItem is not Item item) return;
        if (item.Dir) await List(Join(_dir, item.Name));
        else await Open(Join(_dir, item.Name));
    }

    private async void OnOpen(object sender, MouseButtonEventArgs e) => await OpenSelected();
    private async void OnEntryKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await OpenSelected(); }
    private async void OnGo(object sender, RoutedEventArgs e) => await List(PathBox.Text.Trim());
    private async void OnPathKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await List(PathBox.Text.Trim()); }

    private async void OnUp(object sender, RoutedEventArgs e)
    {
        var cut = _dir.LastIndexOf('/');
        await List(cut > 0 ? _dir[..cut] : "/");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_file == null || _text == null) return;
        // the CIC wants the line endings the file had; the editor adds Windows ones
        var text = _text.Contains("\r\n") ? Editor.Text.ReplaceLineEndings("\r\n") : Editor.Text.ReplaceLineEndings("\n");
        var bytes = Encoding.UTF8.GetBytes(text);
        if (await Ask("write", _file, Convert.ToBase64String(bytes)) == null) return;
        _text = text;
        _data = bytes;
        Message.Text = $"saved {bytes.Length:N0} bytes to {_file}";
    }

    private void OnDownload(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = _file![(_file.LastIndexOf('/') + 1)..] };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllBytes(dialog.FileName, _data); Message.Text = "saved to " + dialog.FileName; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message.Text = ex.Message; }
    }

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog();
        if (dialog.ShowDialog(this) != true) return;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(dialog.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message.Text = ex.Message; return; }
        var target = Join(_dir, Path.GetFileName(dialog.FileName));
        if (bytes.Length > 16 * 1024 * 1024) { Message.Text = "larger than 16 MB"; return; }
        if (Entries.Items.Cast<Item>().Any(i => target == Join(_dir, i.Name))
            && MessageBox.Show(this, $"Replace {target}?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (await Ask("write", target, Convert.ToBase64String(bytes)) == null) return;
        await List(_dir);
        Message.Text = $"uploaded {bytes.Length:N0} bytes to {target}";
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        var path = _file!;
        if (await Ask("delete", path) == null) return;
        Clear();
        await List(_dir);
        Message.Text = "deleted " + path;
    }
}
