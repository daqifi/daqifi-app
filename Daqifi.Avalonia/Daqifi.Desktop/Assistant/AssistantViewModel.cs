using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.Assistant;

/// <summary>A question to the person about what the assistant wants to do.</summary>
/// <param name="Lines">Each thing that happens after a yes. Nothing else happens.</param>
public sealed record AssistantQuestion(string Title, IReadOnlyList<string> Lines, string Yes, bool IsDestructive);

/// <summary>
/// The access for an AI assistant: the switch in the settings, the bar while one is connected, its STOP, and the
/// questions. What it can do is in <see cref="AssistantTools"/>.
/// </summary>
/// <remarks>All the members that the views bind change on the UI thread.</remarks>
public sealed partial class AssistantViewModel : ObservableObject, IAssistantHost, IDisposable
{
    private const int MostLines = 50;
    internal static readonly TimeSpan BarTime = TimeSpan.FromSeconds(3);

    private readonly DaqifiViewModel _shell;
    private readonly AssistantSettingsStore _store;
    private readonly string _dataDirectory;
    private readonly IAppLogger _logger;
    private readonly AssistantTools _tools;
    private AssistantServer? _server;
    private bool _isAllowed;

    public AssistantViewModel(DaqifiViewModel shell) : this(shell, AppDataPaths.DataDirectory, AppLogger.Instance)
    {
    }

    internal AssistantViewModel(DaqifiViewModel shell, string dataDirectory, IAppLogger logger)
    {
        _shell = shell;
        _dataDirectory = dataDirectory;
        _logger = logger;
        _store = new AssistantSettingsStore(Path.Combine(dataDirectory, "Assistant.json"));
        _tools = new AssistantTools(shell, this);
    }

    internal UiThread UiThread { get; set; } = UiThread.App;

    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Waits for assistants again when the person left the access on. Call it when the window is there.</summary>
    public void Start()
    {
        if (_store.Load().IsAllowed) { SetAllowed(true); }
    }

    /// <summary>The switch in the settings.</summary>
    public bool IsAllowed
    {
        get => _isAllowed;
        set
        {
            if (_isAllowed == value) { return; }
            if (value) { SetAllowed(true); }
            else { Stop(); }
            _store.Save(new AssistantSettings { IsAllowed = value });
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    [NotifyCanExecuteChangedFor(nameof(StopAssistantCommand))]
    private bool _isConnected;

    /// <summary>The program of the assistant is gone, and a test that the person allowed goes on. STOP still ends it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    [NotifyCanExecuteChangedFor(nameof(StopAssistantCommand))]
    private bool _isFinishing;

    private bool CanStop => IsConnected || IsFinishing;

    /// <summary>The name that the assistant gave.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private string _name = string.Empty;

    /// <summary>What it does now, or did last.</summary>
    [ObservableProperty]
    private string _activity = string.Empty;

    /// <summary>What it did, the newest first.</summary>
    public ObservableCollection<string> Lines { get; } = [];

    public bool HasLines => Lines.Count > 0;

    public string Headline => IsConnected ? $"{Name} is connected" : IsFinishing ? $"{Name} disconnected, its work goes on" : _isStopped ? $"You stopped {Name}" : $"{Name} disconnected";

    /// <summary>
    /// The bar shows. It stays a moment after the end: without it the page moves up at once, and the second click of a
    /// double click on STOP would hit what comes there, such as REC.
    /// </summary>
    [ObservableProperty]
    private bool _isBarShown;

    /// <summary>The end of the bar, for tests.</summary>
    internal Task BarEnd { get; private set; } = Task.CompletedTask;

    private bool _isStopped;

    partial void OnIsConnectedChanged(bool value) => ShowBar();

    partial void OnIsFinishingChanged(bool value) => ShowBar();

    private void ShowBar()
    {
        if (CanStop) { IsBarShown = true; }
        else { BarEnd = HideBarAsync(); }
    }

    private async Task HideBarAsync()
    {
        await Task.Delay(BarTime, Time);
        if (!CanStop) { IsBarShown = false; }
    }

    /// <summary>The command for Claude Code, and the same program for each other assistant.</summary>
    public static string ClaudeCodeSetup
    {
        get
        {
            var variables = string.Concat(AssistantEndpoint.Variables.Select(v => $" --env {Quoted($"{v.Key}={v.Value}")}"));
            return $"claude mcp add daqifi --scope user{variables} -- {Quoted(AssistantEndpoint.Program)} {AssistantEndpoint.Argument}";
        }
    }

    /// <summary>The entry for the settings file of Claude Desktop, Cursor and others.</summary>
    public static string JsonSetup
    {
        get
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteStartObject("mcpServers");
                writer.WriteStartObject("daqifi");
                writer.WriteString("command", AssistantEndpoint.Program);
                writer.WriteStartArray("args");
                writer.WriteStringValue(AssistantEndpoint.Argument);
                writer.WriteEndArray();
                if (AssistantEndpoint.Variables is { Count: > 0 } variables)
                {
                    writer.WriteStartObject("env");
                    foreach (var (name, value) in variables) { writer.WriteString(name, value); }
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
    }

    private static string Quoted(string text) =>
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '\\' or '.' or '-' or '_' or ':' or '=') && !text.Contains('\\') ? text : $"\"{text}\"";

    /// <summary>
    /// STOP: nothing that the assistant started goes on, and no assistant can connect until the person turns the access on.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopAssistant()
    {
        _shell.AddAppNotification($"You stopped {Name}. To let an assistant connect again, turn on Settings > AI ASSISTANT.");
        _isStopped = true;
        IsAllowed = false;
    }

    private void SetAllowed(bool isAllowed)
    {
        _isAllowed = isAllowed;
        if (isAllowed)
        {
            _server = new AssistantServer(AssistantEndpoint.NameFor(_dataDirectory), Path.Combine(_dataDirectory, "assistant.lock"), this, _logger);
            _server.Start();
        }

        OnPropertyChanged(nameof(IsAllowed));
    }

    /// <summary>Ends the access now, on the UI thread. The outputs come first: the rest can take a moment.</summary>
    private void Stop()
    {
        _server?.Dispose();
        _server = null;
        EndWork();
        SetAllowed(false);
        IsFinishing = false;
        IsConnected = false;
        Activity = string.Empty;
    }

    /// <summary>The app closes, and the access is on again at its next start. Call it before the devices are disconnected.</summary>
    public void Dispose()
    {
        WhyStopped = AppClosed;
        if (_server is not null) { Stop(); }
    }

    /// <summary>Shows what the assistant does.</summary>
    internal void Note(string text) => UiThread.RunOrPost(() =>
    {
        Activity = text;
        Lines.Insert(0, $"{Time.GetLocalNow():HH:mm:ss}  {text}");
        while (Lines.Count > MostLines) { Lines.RemoveAt(MostLines); }
        OnPropertyChanged(nameof(HasLines));
        _logger.Information($"AI assistant: {text}");
    });

    void IAssistantHost.OnConnected(string name) => UiThread.RunOrPost(() =>
    {
        if (!_isAllowed) { return; }
        _isStopped = false;
        Name = name;
        IsConnected = true;
        Note($"{name} connected");
    });

    void IAssistantHost.OnDisconnected() => UiThread.RunOrPost(() =>
    {
        if (!IsConnected) { return; }
        IsFinishing = Question is null && _work is { Task.IsCompleted: false };
        IsConnected = false;
        Note($"{Name} disconnected");
        if (IsFinishing) { Activity = _work!.Status.Action; }
        ReleaseWhenWorkEnds();
    });

    async Task<JsonElement> IAssistantHost.CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (AssistantToolList.All.FirstOrDefault(t => t.Name == tool) is not { } known)
        {
            throw new AssistantRefusal($"This version of DAQiFi has no tool '{tool}'. Restart the assistant, so that it reads the tools again.");
        }

        if (tool != "check_action") { Note(known.Title); }
        var result = await known.Run(_tools, arguments, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(result, AssistantJson.Default.GetTypeInfo(result.GetType())!);
    }
}
