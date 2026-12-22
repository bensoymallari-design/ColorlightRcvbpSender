using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ColorlightRcvbpSender.Core;

namespace ColorlightRcvbpSender;

public partial class MainWindow : Window
{
    private readonly PlayerClient _player = new();
    private readonly CltClient _clt = new();
    private readonly ObservableCollection<InterfaceInfo> _interfaces = [];

    private string _via = "player";
    private byte[]? _file;
    private RcvbpSummary? _summary;
    private DetectedCard? _card;
    private int _action;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        InterfaceBox.ItemsSource = _interfaces;
        PrivilegeText.Text = FrameTransport.PrivilegeHint();
        DragDrop.SetAllowDrop(DropZone, true);
        DropZone.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        DropZone.AddHandler(DragDrop.DropEvent, OnDrop);
        Opened += (_, _) => RefreshInterfaces();
        UpdateActions();
    }

    private async void OnChooseFile(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Colorlight parameter file",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Colorlight parameter file") { Patterns = ["*.rcvbp", "*.rcvp"] }
            ]
        });
        if (files.Count == 0)
            return;
        await using var stream = await files[0].OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        LoadFile(memory.ToArray(), files[0].Name);
    }

    private void OnLoadSample(object? sender, RoutedEventArgs e)
    {
        var fixture = FindFixture();
        if (fixture is not null)
        {
            LoadFile(File.ReadAllBytes(fixture), Path.GetFileName(fixture));
            Log("Loaded the practice sample. It is for the file inspector only, not a cabinet configuration.");
            return;
        }
        LoadFile(RcvbpFile.BuildSample(), "sample-5a-75e.rcvbp");
        Log("Loaded the practice sample. It is for the file inspector only, not a cabinet configuration.");
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var file = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault();
        if (file is null)
            return;
        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        LoadFile(memory.ToArray(), file.Name);
    }

    private void LoadFile(byte[] bytes, string name)
    {
        try
        {
            var summary = RcvbpFile.Inspect(bytes, name);
            _file = bytes;
            _summary = summary;
            ShowSummary(summary);
            Log($"Opened {name}.");
            UpdateActions();
        }
        catch (Exception ex)
        {
            _file = null;
            _summary = null;
            SummaryPanel.IsVisible = false;
            Log(ex.Message);
            UpdateActions();
        }
    }

    private void ShowSummary(RcvbpSummary summary)
    {
        SummaryPanel.IsVisible = true;
        var crc = summary.CrcOk is null ? "" : summary.CrcOk.Value ? " · checksum ok" : " · checksum mismatch";
        FileHeading.Text = $"{summary.Filename} · {summary.Variant.ToUpperInvariant()} · {summary.Bytes} bytes · version {summary.Version}{crc}";
        MetricPanel.Children.Clear();
        if (summary.Main is { } main)
        {
            AddMetric("Module", $"{main.ModuleWidth} × {main.ModuleHeightStored}");
            AddMetric("Scan", $"1/{main.Scan}");
            AddMetric("Control area", $"{main.MaxWidth} × {main.MaxHeight}");
            AddMetric("Chip id", main.ChipIdHex);
            AddMetric("Gray", $"{main.GrayLevel}-bit");
            AddMetric("Gamma", main.Gamma.ToString("0.00"));
            AddMetric("Line direction", main.LineDirLabel);
            AddMetric("Data groups", main.ThirtyTwoGroup ? "32-group flag set" : "32-group flag clear");
        }
        else
        {
            AddMetric("Main record", "Missing");
        }

        WarningText.Text = summary.Warnings.Count == 0
            ? "File checks passed for a 5A-75E."
            : string.Join(Environment.NewLine, summary.Warnings);
        WarningText.Foreground = summary.Warnings.Count == 0 ? Brush.Parse("#9AABBD") : Brush.Parse("#F0B429");

        RecordList.Children.Clear();
        foreach (var record in summary.Records)
        {
            RecordList.Children.Add(new TextBlock
            {
                Text = $"{record.Id}  {record.Name}  ·  {record.Bytes} bytes  ·  {(record.Empty ? "Empty" : "Present")}",
                Foreground = Brush.Parse("#9AABBD"),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private void AddMetric(string label, string value)
    {
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = label, Foreground = Brush.Parse("#9AABBD"), FontSize = 12 });
        panel.Children.Add(new TextBlock { Text = value, FontWeight = FontWeight.SemiBold });
        MetricPanel.Children.Add(new Border
        {
            Classes = { "metric" },
            Child = panel
        });
    }

    private void OnPlayerTab(object? sender, RoutedEventArgs e) => ShowVia("player");
    private void OnCltTab(object? sender, RoutedEventArgs e) => ShowVia("clt");
    private void OnDirectTab(object? sender, RoutedEventArgs e) => ShowVia("direct");

    private void ShowVia(string via)
    {
        _via = via;
        _card = null;
        PlayerPanel.IsVisible = via == "player";
        CltPanel.IsVisible = via == "clt";
        DirectPanel.IsVisible = via == "direct";
        SetTab(PlayerTab, via == "player");
        SetTab(CltTab, via == "clt");
        SetTab(DirectTab, via == "direct");
        CardList.Children.Clear();
        TargetText.Text = via == "direct"
            ? "Direct cable detection is read-only. Switch to a player or CLTPlatform to send the file."
            : "Detect a receiving card, then choose it here.";
        SaveConfirmPanel.IsVisible = false;
        UpdateActions();
    }

    private static void SetTab(Button button, bool selected)
    {
        button.Classes.Set("selected", selected);
    }

    private async void OnPlayerDetect(object? sender, RoutedEventArgs e)
    {
        var id = BeginAction("Detecting receiving cards on the player…");
        try
        {
            var cards = await _player.DetectAsync(
                PlayerHost.Text ?? "",
                PlayerPort.Text ?? "",
                PlayerUser.Text ?? "admin",
                PlayerPassword.Text ?? "");
            if (id != _action)
                return;
            ShowCards(cards);
            FinishAction(id, cards.Count == 0 ? "The player did not report a receiving card." : $"Found {cards.Count} receiving card(s).");
        }
        catch (Exception ex)
        {
            FinishAction(id, ex.Message);
        }
    }

    private async void OnCltDetect(object? sender, RoutedEventArgs e)
    {
        var id = BeginAction("Asking CLTPlatform for receiving cards…");
        try
        {
            var cards = await _clt.DetectAsync(CltHost.Text ?? "", CltPort.Text ?? "");
            if (id != _action)
                return;
            ShowCards(cards);
            FinishAction(id, cards.Count == 0 ? "CLTPlatform did not report a receiving card." : $"Found {cards.Count} receiving card(s).");
        }
        catch (Exception ex)
        {
            FinishAction(id, ex.Message);
        }
    }

    private void OnRefreshInterfaces(object? sender, RoutedEventArgs e) => RefreshInterfaces();

    private void RefreshInterfaces()
    {
        try
        {
            var selected = (InterfaceBox.SelectedItem as InterfaceInfo)?.Name;
            _interfaces.Clear();
            foreach (var item in FrameTransport.ListInterfaces())
                _interfaces.Add(item);
            InterfaceBox.SelectedItem = _interfaces.FirstOrDefault(item => item.Name == selected)
                ?? _interfaces.FirstOrDefault(item => item.Up && item.Wired)
                ?? _interfaces.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log(ex.Message);
        }
    }

    private async void OnDirectDetect(object? sender, RoutedEventArgs e)
    {
        if (InterfaceBox.SelectedItem is not InterfaceInfo iface)
        {
            Log("Choose a network interface first.");
            return;
        }

        var id = BeginAction($"Looking for a Colorlight card on {iface.Label}…");
        try
        {
            var cards = await Task.Run(() => CardDiscovery.Discover(iface.Name));
            if (id != _action)
                return;
            CardList.Children.Clear();
            if (cards.Count == 0)
            {
                FinishAction(id, "No Colorlight card answered on that interface.");
                return;
            }

            foreach (var card in cards)
            {
                CardList.Children.Add(new TextBlock
                {
                    Text = card.Label,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            FinishAction(id, $"Found {cards.Count} card(s). Direct detection does not send the parameter file.");
        }
        catch (Exception ex)
        {
            FinishAction(id, ex.Message);
        }
    }

    private void ShowCards(IReadOnlyList<DetectedCard> cards)
    {
        CardList.Children.Clear();
        _card = null;
        foreach (var card in cards)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = card.LooksLike5A75E ? $"{card.Title}  ·  {card.Detail}  ·  5A-75E" : $"{card.Title}  ·  {card.Detail}"
            };
            button.Click += (_, _) => SelectCard(card, button);
            CardList.Children.Add(button);
        }
        if (cards.Count == 1)
            SelectCard(cards[0], (Button)CardList.Children[0]);
        UpdateActions();
    }

    private void SelectCard(DetectedCard card, Button button)
    {
        _card = card;
        foreach (var child in CardList.Children.OfType<Button>())
            child.Classes.Set("selected", child == button);
        TargetText.Text = $"Selected {card.Title}, {card.Detail}.";
        UpdateActions();
    }

    private async void OnSend(object? sender, RoutedEventArgs e) => await Transfer(save: false);

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (!SaveConfirmPanel.IsVisible)
        {
            SaveConfirmPanel.IsVisible = true;
            SaveConfirmBox.Text = "";
            Log("Type SAVE, then click Save to receiver again.");
            return;
        }
        if (!string.Equals(SaveConfirmBox.Text?.Trim(), "SAVE", StringComparison.Ordinal))
        {
            Log("Type SAVE to confirm writing flash.");
            return;
        }
        await Transfer(save: true);
        SaveConfirmPanel.IsVisible = false;
    }

    private async Task Transfer(bool save)
    {
        if (_file is null || _summary is null || _card is null)
        {
            Log("Open a parameter file and select a receiving card first.");
            return;
        }
        if (_summary.Warnings.Any(warning => warning.Contains("Do not send", StringComparison.OrdinalIgnoreCase)))
        {
            Log("This file failed a safety check. It was not sent.");
            return;
        }

        var action = save ? "Saving the file to receiver flash…" : "Sending the file to the card…";
        var id = BeginAction(action);
        try
        {
            if (_via == "player")
            {
                await _player.SendAsync(
                    PlayerHost.Text ?? "",
                    PlayerPort.Text ?? "",
                    PlayerUser.Text ?? "admin",
                    PlayerPassword.Text ?? "",
                    _card.PortIndex,
                    _card.ReceiverIndex,
                    _file,
                    save);
            }
            else if (_via == "clt")
            {
                var path = Path.Combine(Path.GetTempPath(), $"colorlight-{Guid.NewGuid():N}.rcvbp");
                await File.WriteAllBytesAsync(path, _file);
                try
                {
                    await _clt.SendAsync(CltHost.Text ?? "", CltPort.Text ?? "", _card, path, save);
                }
                finally
                {
                    try { File.Delete(path); } catch (IOException) { }
                }
            }
            else
            {
                throw new InvalidOperationException("Send the file through a player or CLTPlatform.");
            }

            FinishAction(id, save
                ? "The player or CLTPlatform accepted the save. Power-cycle one cabinet and confirm the picture before saving the rest of the screen."
                : "The player or CLTPlatform accepted the send. The card keeps these settings until it loses power.");
        }
        catch (Exception ex)
        {
            FinishAction(id, ex.Message);
        }
    }

    private async void OnReadBack(object? sender, RoutedEventArgs e)
    {
        if (_card is null)
        {
            Log("Select a receiving card first.");
            return;
        }

        var id = BeginAction("Reading the current parameter file back…");
        try
        {
            byte[] bytes;
            if (_via == "player")
            {
                bytes = await _player.ReadBackAsync(
                    PlayerHost.Text ?? "",
                    PlayerPort.Text ?? "",
                    PlayerUser.Text ?? "admin",
                    PlayerPassword.Text ?? "",
                    _card.PortIndex,
                    _card.ReceiverIndex);
            }
            else if (_via == "clt")
            {
                var path = Path.Combine(Path.GetTempPath(), $"colorlight-read-{Guid.NewGuid():N}.rcvbp");
                await _clt.ReadBackAsync(CltHost.Text ?? "", CltPort.Text ?? "", _card, path);
                bytes = await File.ReadAllBytesAsync(path);
                try { File.Delete(path); } catch (IOException) { }
            }
            else
            {
                throw new InvalidOperationException("Read the file back through a player or CLTPlatform.");
            }

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the parameter file read from the card",
                SuggestedFileName = "receiver-readback.rcvbp",
                FileTypeChoices =
                [
                    new FilePickerFileType("Colorlight parameter file") { Patterns = ["*.rcvbp"] }
                ]
            });
            if (file is not null)
            {
                await using var stream = await file.OpenWriteAsync();
                await stream.WriteAsync(bytes);
            }
            if (id != _action)
                return;
            LoadFile(bytes, file?.Name ?? "receiver-readback.rcvbp");
            FinishAction(id, "Read the current file back from the card.");
        }
        catch (Exception ex)
        {
            FinishAction(id, ex.Message);
        }
    }

    private int BeginAction(string message)
    {
        _action += 1;
        _busy = true;
        Log(message);
        UpdateActions();
        return _action;
    }

    private void FinishAction(int id, string message)
    {
        if (id != _action)
            return;
        _busy = false;
        Log(message);
        UpdateActions();
    }

    private void UpdateActions()
    {
        var canTalk = !_busy && _via != "direct" && _card is not null;
        var canSend = canTalk && _file is not null;
        OpenButton.IsEnabled = !_busy;
        SampleButton.IsEnabled = !_busy;
        PlayerDetectButton.IsEnabled = !_busy;
        CltDetectButton.IsEnabled = !_busy;
        DirectDetectButton.IsEnabled = !_busy;
        RefreshInterfacesButton.IsEnabled = !_busy;
        PlayerTab.IsEnabled = !_busy;
        CltTab.IsEnabled = !_busy;
        DirectTab.IsEnabled = !_busy;
        ReadButton.IsEnabled = canTalk;
        SendButton.IsEnabled = canSend;
        SaveButton.IsEnabled = canSend;
        Cursor = _busy ? new Cursor(StandardCursorType.Wait) : Cursor.Default;
    }

    private void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        void Write()
        {
            LogBox.Text = line;
            StatusText.Text = message;
        }
        Dispatcher.UIThread.Post(Write);
    }

    private static string? FindFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures", "sample-5a-75e.rcvbp");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }
}
