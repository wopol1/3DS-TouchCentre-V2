using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Styling;
using TouchCentre.App.Platform;
using TouchCentre.Core;
using Avalonia.Controls.ApplicationLifetimes;
using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace TouchCentre.App;

internal sealed class MainWindow : Window
{
    private static readonly string[] Palette =
    [
        "#FFFFFF", "#2FA8E0", "#2563EB", "#6CC04A",
        "#10B981", "#1FBFB8", "#F7C72B", "#F59B23",
        "#E8505B", "#EC4899", "#8E6CC9", "#6366F1",
        "#A855F7", "#F43F5E", "#64748B", "#334155",
    ];

    private sealed record SyncedProfiles(List<DeckSlot> Deck, List<DeckProfile> Profiles, long UpdatedUtc = 0);
    private string BuildSignedProfilePayload() =>
        JsonSerializer.Serialize(new SyncedProfiles(_config.Deck, _config.Profiles, _profilesUpdatedUtc));    
    private readonly string _stampPath = Path.Combine(JsonFile.DefaultDirectory, "profiles.stamp");
    private long _profilesUpdatedUtc;
    private string _lastProfilesJson = "";
    private Action? _refreshDeckTab;
    private Action<string?, int>? _selectDeckView;
    private bool _applyingSync;

    private readonly Ellipse _dot = new() { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };

    private readonly string _configPath = Path.Combine(JsonFile.DefaultDirectory, "config.json");
    private readonly AppConfig _config;
    private readonly PairingManager _pairing = new(Path.Combine(JsonFile.DefaultDirectory, "paired.json"));
    private readonly InputController? _controller;
    private readonly TouchServer? _server;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private readonly TextBlock _status = new() { FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _address = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _pin = new() { FontSize = 28, FontWeight = FontWeight.Bold, LetterSpacing = 4 };
    private readonly TextBlock _problem = new() { Classes = { "problem" }, IsVisible = false };
    private readonly StackPanel _accessBanner = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 8,
        IsVisible = false,
        Margin = new Thickness(0, 4, 0, 0),
    };
    private readonly DispatcherTimer _accessTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _appWatchTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly MacGamepad? _macGamepad;
    private readonly WindowsGamepad? _windowsGamepad;
    private readonly DispatcherTimer _dsuTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _frontApp;
    private string? _lastPushedProfile;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayStatusItem;
    private bool _quitting;
    private NativeMenuItem? _trayProfileItem;
    private readonly WindowIcon _iconWaiting = CreateStatusIcon(245, 155, 35);
    private readonly WindowIcon _iconConnected = CreateStatusIcon(108, 192, 74);
    private readonly WindowIcon _iconGamepad = CreateStatusIcon(26, 175, 224);

    private static readonly SolidColorBrush BrushWaiting = new(Color.Parse("#F59B23"));
    private static readonly SolidColorBrush BrushConnected = new(Color.Parse("#6CC04A"));
    private static readonly SolidColorBrush BrushGamepad = new(Color.Parse("#1AAFE0"));

    private string? _lastTrayText;
    private string? _lastTrayProfile;
    private string? _lockedProfile; // null = Auto, "__default__" = Default, or profile name
    private NativeMenu? _trayProfilesMenu;
    private const int DeckPages = 2;
    private int _activePage;
    private readonly Button _disconnectBtn = new() { Content = "Disconnect", IsVisible = false };
    private NativeMenuItem? _trayDisconnectItem;
    private bool _vigemInstallAttempted;

    private string SerializeDeckSnapshot() =>
        JsonSerializer.Serialize(new SyncedProfiles(_config.Deck, _config.Profiles, 0));

    private void LoadProfileStamp()
    {
        _lastProfilesJson = SerializeDeckSnapshot();
        if (File.Exists(_stampPath) && long.TryParse(File.ReadAllText(_stampPath).Trim(), out var ts))
            _profilesUpdatedUtc = ts;
    }

    private void SaveProfileStamp()
    {
        Directory.CreateDirectory(JsonFile.DefaultDirectory);
        File.WriteAllText(_stampPath, _profilesUpdatedUtc.ToString());
    }
    private static async Task<bool> InstallViGEmBusAsync()
    {
        const string url = "https://github.com/nefarius/ViGEmBus/releases/download/v1.22.0/ViGEmBus_1.22.0_x64_x86_arm64.exe";
        const string expectedSha256 = "89220A7865076B342892F98865F3499FB7C4CFD673159E89D352C360FD014C6A";
        var tempPath = Path.Combine(Path.GetTempPath(), "ViGEmBus_Setup.exe");

        using var http = new HttpClient();
        await using (var src = await http.GetStreamAsync(url))
        await using (var dst = File.Create(tempPath))
            await src.CopyToAsync(dst);

        await using (var verify = File.OpenRead(tempPath))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(verify));
            if (!string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(tempPath); } catch { }
                throw new InvalidDataException("ViGEmBus installer checksum mismatch.");
            }
        }

        var psi = new ProcessStartInfo(tempPath, "/passive /norestart")
        {
            UseShellExecute = true,
            Verb = "runas",
        };

        using var proc = Process.Start(psi);
        if (proc is null) return false;
        await proc.WaitForExitAsync();

        try { File.Delete(tempPath); } catch { }
        return proc.ExitCode is 0 or 3010 || ViGEmGamepad.IsDriverAvailable();
    }
    
    private async Task RestartAppAsync()
        {
            try
            {
                if (_server is not null)
                    await _server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                if (_controller is not null)
                    await _controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch { }

            if (Environment.ProcessPath is { } exe)
            {
                Process.Start(new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
                });
            }

            QuitApp();
        }
    private static void EnsureDeckPages(List<DeckSlot> deck)
    {
        int target = AppConfig.DeckSize * DeckPages;
        while (deck.Count < target)
            deck.Add(new DeckSlot { Label = $"{deck.Count + 1}", Color = "#FFFFFF" });
    }

    private bool IsDarkTheme => _config.Theme switch
    {
        "Light" => false,
        "Dark" => true,
        _ => ActualThemeVariant == ThemeVariant.Dark,
    };

    private string ActiveProfileName
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(_lastPushedProfile) || _lastPushedProfile == "__default__"
                ? "Default"
                : _lastPushedProfile;
            var prefix = _lockedProfile is null ? "Auto: " : "";
            return $"{prefix}{name} (P{_activePage + 1})";
        }
    }

    private void ApplyTheme()
    {
        if (Application.Current is null) return;
        Application.Current.RequestedThemeVariant = _config.Theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        PushActiveDeck(force: true);
    }

    private void ToggleTheme()
    {
        _config.Theme = IsDarkTheme ? "Light" : "Dark";
        ApplyTheme();
        Edited();
    }
    private void SetupTray()
    {
        _trayStatusItem = new NativeMenuItem("Waiting for 3DS") { IsEnabled = false };
        _trayProfilesMenu = new NativeMenu();
        _trayProfileItem = new NativeMenuItem("Profile: Default") { Menu = _trayProfilesMenu };
        RebuildTrayProfiles();

        var showItem = new NativeMenuItem("Show TouchCentre");
        showItem.Click += (_, _) => ShowFromTray();

        _trayDisconnectItem = new NativeMenuItem("Disconnect 3DS") { IsEnabled = false };
                _trayDisconnectItem.Click += (_, _) => _server?.DisconnectClient();

        var quitItem = new NativeMenuItem("Quit TouchCentre");
        quitItem.Click += (_, _) => QuitApp();

        var menu = new NativeMenu();
        menu.Items.Add(_trayStatusItem);
        menu.Items.Add(_trayProfileItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(showItem);
        menu.Items.Add(_trayDisconnectItem);
        menu.Items.Add(quitItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "3DS TouchCentre",
            Icon = _iconWaiting,
            Menu = menu,
        };
        _trayIcon.Clicked += (_, _) => ShowFromTray();

        if (Application.Current is not null)
            TrayIcon.SetIcons(Application.Current, new TrayIcons { _trayIcon });

        if (Application.Current?.TryGetFeature<IActivatableLifetime>() is { } activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Reopen)
                    Dispatcher.UIThread.Post(ShowFromTray);
            };
        }

        Closing += (_, e) =>
        {
            // Quit on Windows X button, macOS Cmd+Q, Dock Quit, and OS shutdown.
            if (OperatingSystem.IsWindows() ||
                e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
            {
                QuitApp();
                return;
            }

            if (!_quitting)
            {
                e.Cancel = true;
                _dsuTimer.Stop();
                Hide();
            }
        };
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_windowsGamepad is not null || _macGamepad is not null)
            _dsuTimer.Start();
    }

    private void QuitApp()
    {
        if (_quitting) return;
        _quitting = true;

        _accessTimer.Stop();
        _appWatchTimer.Stop();
        _dsuTimer.Stop();
        if (_saveTimer.IsEnabled) SaveNow();
        _controller?.ReleaseAll();
        _trayIcon?.Dispose();
        _trayIcon = null;

        // Stop background listeners without blocking the UI thread.
        _ = _server?.DisposeAsync();
        _ = _controller?.DisposeAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Close();
    }

    private void UpdateTrayStatus(string text, WindowIcon icon)
    {
        if (_trayIcon is null || _trayStatusItem is null) return;
        var profile = _lockedProfile is null ? ActiveProfileName : $"{ActiveProfileName} (Locked)";
        if (text == _lastTrayText && profile == _lastTrayProfile) return;
        _lastTrayText = text;
        _lastTrayProfile = profile;

        _trayStatusItem.Header = text;
        if (_trayProfileItem is not null) _trayProfileItem.Header = $"Profile: {profile}";
        _trayIcon.ToolTipText = $"3DS TouchCentre — {text} ({profile})";
        _trayIcon.Icon = icon;
    }

    private void RebuildTrayProfiles()
    {
        if (_trayProfilesMenu is null) return;
        _trayProfilesMenu.Items.Clear();

        void AddChoice(string title, string? lockKey)
        {
            var item = new NativeMenuItem(title)
            {
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = _lockedProfile == lockKey,
            };
            item.Click += (_, _) =>
            {
                _lockedProfile = lockKey;
                RebuildTrayProfiles();
                PushActiveDeck(force: true);
            };
            _trayProfilesMenu.Items.Add(item);
        }

        AddChoice("Auto (by active app)", null);
        _trayProfilesMenu.Items.Add(new NativeMenuItemSeparator());
        AddChoice("Default", "__default__");

        foreach (var p in _config.Profiles)
        {
            var name = string.IsNullOrWhiteSpace(p.Name) ? "Unnamed" : p.Name;
            AddChoice(name, name);
        }
    }

    private void CycleProfile(int delta)
    {
        var keys = new List<string?> { null, "__default__" };
        keys.AddRange(_config.Profiles.Select(p => string.IsNullOrWhiteSpace(p.Name) ? "Unnamed" : p.Name));

        int current = keys.IndexOf(_lockedProfile);
        if (current < 0) current = 0;

        int next = (current + delta % keys.Count + keys.Count) % keys.Count;
        _lockedProfile = keys[next];
        _activePage = 0;
        RebuildTrayProfiles();
        PushActiveDeck(force: true);
        _selectDeckView?.Invoke(_lastPushedProfile, _activePage);
    }

    private static WindowIcon CreateStatusIcon(byte r, byte g, byte b)
    {
        const int size = 32;
        var bitmap = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using (var fb = bitmap.Lock())
        {
            var row = new byte[size * 4];
            float center = (size - 1) / 2f;
            float radius = size / 2f - 4f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - center, dy = y - center;
                    bool inside = dx * dx + dy * dy <= radius * radius;
                    int i = x * 4;
                    row[i + 0] = inside ? b : (byte)0;
                    row[i + 1] = inside ? g : (byte)0;
                    row[i + 2] = inside ? r : (byte)0;
                    row[i + 3] = inside ? (byte)255 : (byte)0;
                }
                Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
            }
        }

        return new WindowIcon(bitmap);
    }
    public MainWindow()
    {
        Title = "3DS TouchCentre";
        Width = 960;
        Height = 700;
        MinWidth = 820;
        MinHeight = 600;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://TouchCentre/Assets/icon.png")));
        ShowDot();

        _config = JsonFile.LoadConfig(_configPath, out var warning);
        LoadProfileStamp();
        ApplyTheme();
        ActualThemeVariantChanged += (_, _) => PushActiveDeck(force: true);

        if (warning is not null) ShowProblem(warning);

        var injector = CreateInjector();
        if (injector is null)
        {
            _status.Text = "Unsupported system";
            ShowProblem("TouchCentre can only control Windows and macOS.");
        }
        else
        {
            _windowsGamepad = OperatingSystem.IsWindows() ? new WindowsGamepad() : null;
            _macGamepad = OperatingSystem.IsMacOS() ? new MacGamepad(injector) : null;
            IGamepad? gamepad = _windowsGamepad ?? (IGamepad?)_macGamepad;
            _controller = new InputController(injector, _config, gamepad: gamepad);
            _controller.GamepadModeChanged += on => Dispatcher.UIThread.Post(() => ShowMode(on));
            _controller.ToggleThemeRequested += () => Dispatcher.UIThread.Post(ToggleTheme);
            _server = new TouchServer(_controller, _pairing, _config);
            _server.ClientChanged += name => Dispatcher.UIThread.Post(() => ShowClient(name));
            _server.Error += message => Dispatcher.UIThread.Post(() => ShowProblem(message));
            _server.Log += WriteLog;
            _server.PageRequested += delta => Dispatcher.UIThread.Post(() =>
            {
                _activePage = (_activePage + delta % DeckPages + DeckPages) % DeckPages;
                PushActiveDeck(force: true);
                _selectDeckView?.Invoke(_lastPushedProfile, _activePage);
            });
            _server.ProfileRequested += delta => Dispatcher.UIThread.Post(() => CycleProfile(delta));
            _server.ProfilesReceived += json => Dispatcher.UIThread.Post(() => ApplySyncedProfiles(json));
        }

        _pairing.PinChanged += () => Dispatcher.UIThread.Post(() => _pin.Text = _pairing.Pin);
        _pin.Text = _pairing.Pin;
        _saveTimer.Tick += (_, _) => SaveNow();

        Content = BuildLayout();
        StartServer();
        SetupTray();
        PushActiveDeck(force: true);

        if (OperatingSystem.IsWindows() && !ViGEmGamepad.IsDriverAvailable())
        {
            Opened += async (_, _) =>
            {
                if (_vigemInstallAttempted) return;
                _vigemInstallAttempted = true;

                ShowProblem("ViGEmBus driver missing — downloading and installing...");
                try
                {
                    if (await InstallViGEmBusAsync())
                    {
                        await RestartAppAsync();
                    }
                    else
                    {
                        ShowProblem("ViGEmBus installation was cancelled or failed. Controller mode will be unavailable.");
                    }
                }
                catch (Exception ex)
                {
                    ShowProblem($"ViGEmBus install failed: {ex.Message}");
                }
            };
        }
    }

    private readonly object _logGate = new();

    private void WriteLog(string message)
    {
        var path = Path.Combine(JsonFile.DefaultDirectory, "connection.log");
        try
        {
            lock (_logGate)
            {
                Directory.CreateDirectory(JsonFile.DefaultDirectory);
                // Start again rather than growing without limit.
                if (new FileInfo(path) is { Exists: true, Length: > 500_000 }) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern IntPtr ObjcGetClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr SelRegisterName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcMsgSend(IntPtr receiver, IntPtr selector);

    private static string? GetMacFrontmostApp()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            var wsClass = ObjcGetClass("NSWorkspace");
            var ws = ObjcMsgSend(wsClass, SelRegisterName("sharedWorkspace"));
            var app = ObjcMsgSend(ws, SelRegisterName("frontmostApplication"));
            if (app == IntPtr.Zero) return null;
            var nsName = ObjcMsgSend(app, SelRegisterName("localizedName"));
            if (nsName == IntPtr.Zero) return null;
            var utf8 = ObjcMsgSend(nsName, SelRegisterName("UTF8String"));
            return utf8 == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static string? GetWindowsFrontmostApp()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            GetWindowThreadProcessId(hwnd, out var pid);
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetFrontmostApp() =>
        OperatingSystem.IsMacOS() ? GetMacFrontmostApp() :
        OperatingSystem.IsWindows() ? GetWindowsFrontmostApp() :
        null;
    
    private static IInputInjector? CreateInjector()
    {
        if (OperatingSystem.IsWindows()) return new WindowsInjector();
        if (OperatingSystem.IsMacOS()) return new MacInjector();
        return null;
    }

    private void PushActiveDeck(bool force = false)
    {
        if (_server is null) return;

        List<DeckSlot> resolved;
        string profileKey;

        if (_lockedProfile == "__default__")
        {
            resolved = _config.Deck;
            profileKey = "__default__";
        }
        else if (_lockedProfile is not null)
        {
            var pinned = _config.Profiles.FirstOrDefault(p =>
                (string.IsNullOrWhiteSpace(p.Name) ? "Unnamed" : p.Name) == _lockedProfile);
            if (pinned is not null)
            {
                resolved = pinned.Deck;
                profileKey = _lockedProfile;
            }
            else
            {
                _lockedProfile = null;
                resolved = _config.ResolveDeck(_frontApp);
                profileKey = ReferenceEquals(resolved, _config.Deck)
                    ? "__default__"
                    : _config.Profiles.FirstOrDefault(p => ReferenceEquals(p.Deck, resolved))?.Name ?? "__default__";
            }
        }
        else
        {
            resolved = _config.ResolveDeck(_frontApp);
            profileKey = ReferenceEquals(resolved, _config.Deck)
                ? "__default__"
                : _config.Profiles.FirstOrDefault(p => ReferenceEquals(p.Deck, resolved))?.Name ?? "__default__";
        }

        if (!force && profileKey == _lastPushedProfile) return;
        _lastPushedProfile = profileKey;

        EnsureDeckPages(resolved);
        var effective = _config.Clone();
        effective.Deck = resolved
            .Skip(_activePage * AppConfig.DeckSize)
            .Take(AppConfig.DeckSize)
            .Select(s => s.Clone())
            .ToList();
        _server.UpdateConfig(effective, ActiveProfileName, IsDarkTheme);
        ShowStatus();
    }

    private void StartServer()
    {
        if (_server is null) return;
        try
        {
            _server.Start(_config.Port);
            ShowClient(null);
            var addresses = TouchServer.LocalAddresses().ToList();
            _address.Text = addresses.Count == 0
                ? "No local network found. Connect this computer to the same Wi-Fi as the 3DS."
                : $"This computer: {string.Join(", ", addresses)}  (port {_server.Port})";
        }
        catch (SocketException e)
        {
            _status.Text = "Not listening";
            ShowProblem($"Could not open port {_config.Port}: {e.Message}");
        }

        if (OperatingSystem.IsMacOS())
        {
            void CheckAccess()
            {
                bool granted = MacInjector.HasAccessibilityPermission();
                _accessBanner.IsVisible = !granted;
                if (granted) _accessTimer.Stop();
            }

            _accessTimer.Tick += (_, _) => CheckAccess();
            CheckAccess();
            if (_accessBanner.IsVisible) _accessTimer.Start();
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        {
            _appWatchTimer.Tick += (_, _) =>
            {
                var current = GetFrontmostApp();
                if (current == _frontApp) return;
                _frontApp = current;
                PushActiveDeck();
            };
            _appWatchTimer.Start();
        }
    }

    private string? _client;
    private bool _gamepadMode;

    private void ShowClient(string? name)
    {
        var justConnected = _client is null && name is not null;
        _client = name;
        ShowStatus();
        if (justConnected)
            _server?.RequestProfilesFromConsole();
    }

    private void ShowMode(bool gamepad)
    {
        _gamepadMode = gamepad;
        ShowStatus();
    }

    private void ShowStatus()
    {
        _status.Text = _client is null ? "Waiting for a 3DS..." : $"Connected to {_client}{(_gamepadMode ? " (controller mode)" : "")}";
        ShowDot();

        _disconnectBtn.IsVisible = _client is not null;
        if (_trayDisconnectItem is not null) _trayDisconnectItem.IsEnabled = _client is not null;

        if (_client is null)
            UpdateTrayStatus("Waiting for a 3DS...", _iconWaiting);
        else if (_gamepadMode)
            UpdateTrayStatus($"Controller mode ({_client})", _iconGamepad);
        else
            UpdateTrayStatus($"Connected to {_client}", _iconConnected);
    }

    // Orange while waiting, green when connected, blue in controller mode.
    // Orange while waiting, green when connected, blue in controller mode.
    private void ShowDot() =>
        _dot.Fill = _client is null ? BrushWaiting : _gamepadMode ? BrushGamepad : BrushConnected;

    private void ShowProblem(string message)
    {
        _problem.Text = message;
        _problem.IsVisible = true;
    }

    private void Edited()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        RebuildTrayProfiles();
        PushActiveDeck(force: true);
        try
        {
            JsonFile.Save(_configPath, _config);
            var snapshot = SerializeDeckSnapshot();
            if (!_applyingSync && snapshot != _lastProfilesJson)
            {
                _lastProfilesJson = snapshot;
                _profilesUpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SaveProfileStamp();

                if (_client is not null && _config.Profiles.Count > 0)
                    _server?.SaveProfilesToConsole(BuildSignedProfilePayload());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowProblem($"Could not save: {e.Message}");
        }
    }

    private static void SanitizeSlots(List<DeckSlot> slots)
    {
        foreach (var slot in slots)
        {
            if (slot.Label.Length > 20) slot.Label = slot.Label[..20];
            if (string.IsNullOrWhiteSpace(slot.Color) || slot.Color.Length != 7 || slot.Color[0] != '#')
                slot.Color = "#FFFFFF";
        }
    }

    private void ApplySyncedProfiles(string json)
    {
        SyncedProfiles? data = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                data = JsonSerializer.Deserialize<SyncedProfiles>(json);
                if (data?.Deck is null || data.Profiles is null)
                    data = null; // Ignore legacy SignedProfileEnvelope so this PC overwrites it cleanly
            }
            catch
            {
                ShowProblem("Rejected synced profiles: invalid format.");
                return;
            }
        }

        var consoleUtc = data?.UpdatedUtc ?? 0;

        // Local PC is newer (offline edit) or 2DS has no backup yet -> push signed bundle to 2DS.
        if (data is null || _profilesUpdatedUtc > consoleUtc)
        {
            if (_config.Profiles.Count > 0)
            {
                if (_profilesUpdatedUtc == 0)
                {
                    _profilesUpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SaveProfileStamp();
                }
                _server?.SaveProfilesToConsole(BuildSignedProfilePayload());
            }
            return;
        }   

        // 2DS is newer -> pull into this PC.
        if (consoleUtc > _profilesUpdatedUtc || (_config.Profiles.Count == 0 && data.Profiles.Count > 0))
        {
            try
            {
                _applyingSync = true;
                if (File.Exists(_configPath))
                    File.Copy(_configPath, _configPath + ".bak", overwrite: true);

                SanitizeSlots(data.Deck);
                foreach (var p in data.Profiles) SanitizeSlots(p.Deck);

                if (data.Deck.Count > 0) _config.Deck = data.Deck;
                _config.Profiles = data.Profiles;
                _profilesUpdatedUtc = consoleUtc;
                _lastProfilesJson = SerializeDeckSnapshot();
                SaveProfileStamp();
                JsonFile.Save(_configPath, _config);
                RebuildTrayProfiles();
                PushActiveDeck(force: true);
                _refreshDeckTab?.Invoke();
            }
            finally
            {
                _applyingSync = false;
            }
        }
    }

    private Control BuildLayout()
    {
        _disconnectBtn.Click += (_, _) => _server?.DisconnectClient();

        var openAccessBtn = new Button { Content = "Open Accessibility Settings" };
        openAccessBtn.Click += (_, _) =>
        {
            Process.Start(new ProcessStartInfo("open",
                "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")
            { UseShellExecute = false });
        };
        _accessBanner.Children.Add(new TextBlock
        {
            Text = "Accessibility permission required for input.",
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "problem" },
        });
        _accessBanner.Children.Add(openAccessBtn);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _dot, _status, _disconnectBtn } };
        var left = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { statusRow, _address, _problem, _accessBanner },
        };
        var right = new Border
        {
            Classes = { "bubble" },
            Margin = new Thickness(16, 0, 0, 0),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Pairing PIN", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center },
                    _pin,
                },
            },
        };
        Grid.SetColumn(right, 1);
        var header = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(20, 12),
            Margin = new Thickness(16, 14, 16, 10),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { left, right } },
        };

        var tabs = new TabControl
        {
            Margin = new Thickness(12, 0, 12, 4),
            ItemsSource = new[]
            {
                new TabItem { Header = "Touch buttons", Content = BuildDeckTab() },
                new TabItem { Header = "Console buttons", Content = BuildButtonsTab() },
                new TabItem { Header = "Controller", Content = BuildControllerTab() },
                new TabItem { Header = "Pointer and pairing", Content = BuildSettingsTab() },
            },
        };

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(tabs);
        return root;
    }

    private static Border Card(Control content) =>
        new() { Classes = { "card" }, Margin = new Thickness(4, 8, 4, 10), Child = content };

    private static Control TwoColumns(Control left, Control right)
    {
        var leftCard = Card(left);
        var rightCard = Card(new ScrollViewer { Content = right });
        Grid.SetColumn(rightCard, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,340"), Children = { leftCard, rightCard } };
    }

    private Control BuildDeckTab()
    {
        var profileBox = new ComboBox { Width = 135 };  
        var pageBox = new ComboBox { ItemsSource = new[] { "Page 1", "Page 2" }, SelectedIndex = 0, Width = 95 };
        var editingPage = 0;
        var addProfileBtn = new Button { Content = "+ Profile" };
        var delProfileBtn = new Button { Content = "Delete", IsEnabled = false };
        var profileName = new TextBox { PlaceholderText = "Profile name (e.g. VS Code)", Width = 170 };
        var appMatch = new TextBox { PlaceholderText = "App match (e.g. Code, Dolphin)", Width = 200 };
        var profileMetaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            IsVisible = false,
            Children = { profileName, appMatch },
        };

        var grid = new UniformGrid { Columns = 4, Rows = 3, Height = 300, VerticalAlignment = VerticalAlignment.Top };
        var tiles = new Button[AppConfig.DeckSize];
        var heading = new TextBlock { Classes = { "heading" }, TextWrapping = TextWrapping.Wrap };
        var label = new TextBox { PlaceholderText = "Label shown on the 3DS", MaxLength = 20 };
        var colors = new WrapPanel();
        var hexBox = new TextBox { PlaceholderText = "#RRGGBB", MaxLength = 7, Width = 100 };
        var editor = new ActionEditor();
        var selected = 0;
        var editingProfileIndex = -1; // -1 = Default deck
        var refreshing = false;

        List<DeckSlot> CurrentDeck()
        {
            var d = editingProfileIndex < 0 ? _config.Deck : _config.Profiles[editingProfileIndex].Deck;
            EnsureDeckPages(d);
            return d;
        }

        DeckSlot SlotAt(int i) => CurrentDeck()[editingPage * AppConfig.DeckSize + i];

        void Paint(int i)
        {
            var slot = SlotAt(i);
            var color = Color.TryParse(slot.Color, out var parsed) ? parsed : Color.Parse(Palette[0]);
            var bright = color.R * 299 + color.G * 587 + color.B * 114 > 175000;
            tiles[i].Background = new SolidColorBrush(color);
            tiles[i].Classes.Set("selected", i == selected);
            tiles[i].Content = new TextBlock
            {
                Text = slot.Label,
                FontWeight = FontWeight.SemiBold,
                Foreground = bright ? new SolidColorBrush(Color.Parse("#454B55")) : Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            };
        }

        void Select(int i)
        {
            var previous = selected;
            selected = i;
            Paint(previous);
            Paint(i);
            heading.Text = $"Button {i + 1}";
            refreshing = true;
            label.Text = SlotAt(i).Label;
            hexBox.Text = SlotAt(i).Color;
            editor.Load(SlotAt(i).Action);
            refreshing = false;
        }

        void RefreshProfileList()
        {
            refreshing = true;
            var names = new List<string> { "Default" };
            names.AddRange(_config.Profiles.Select(p => string.IsNullOrWhiteSpace(p.Name) ? "Unnamed" : p.Name));
            profileBox.ItemsSource = names;
            profileBox.SelectedIndex = editingProfileIndex + 1;
            bool isCustom = editingProfileIndex >= 0;
            delProfileBtn.IsEnabled = isCustom;
            profileMetaRow.IsVisible = isCustom;
            if (isCustom)
            {
                profileName.Text = _config.Profiles[editingProfileIndex].Name;
                appMatch.Text = _config.Profiles[editingProfileIndex].AppMatch;
            }
            refreshing = false;
            for (var i = 0; i < tiles.Length; i++) Paint(i);
            Select(selected);
        }

        profileBox.SelectionChanged += (_, _) =>
        {
            if (refreshing || profileBox.SelectedIndex < 0) return;
            editingProfileIndex = profileBox.SelectedIndex - 1;
            RefreshProfileList();
        };

        pageBox.SelectionChanged += (_, _) =>
        {
            if (refreshing || pageBox.SelectedIndex < 0) return;
            editingPage = pageBox.SelectedIndex;
            for (var i = 0; i < tiles.Length; i++) Paint(i);
            Select(selected);
        };

        addProfileBtn.Click += (_, _) =>
        {
            var p = new DeckProfile
            {
                Name = $"Profile {_config.Profiles.Count + 1}",
                AppMatch = "",
                Deck = _config.Deck.Select(s => s.Clone()).ToList(),
            };
            _config.Profiles.Add(p);
            editingProfileIndex = _config.Profiles.Count - 1;
            RefreshProfileList();
            Edited();
        };

        delProfileBtn.Click += (_, _) =>
        {
            if (editingProfileIndex < 0) return;
            _config.Profiles.RemoveAt(editingProfileIndex);
            editingProfileIndex = -1;
            RefreshProfileList();
            Edited();
        };

        profileName.TextChanged += (_, _) =>
        {
            if (refreshing || editingProfileIndex < 0) return;
            _config.Profiles[editingProfileIndex].Name = profileName.Text ?? "";
            Edited();
        };

        appMatch.TextChanged += (_, _) =>
        {
            if (refreshing || editingProfileIndex < 0) return;
            _config.Profiles[editingProfileIndex].AppMatch = appMatch.Text ?? "";
            Edited();
        };

        for (var i = 0; i < tiles.Length; i++)
        {
            var index = i;
            tiles[i] = new Button
            {
                Classes = { "tile" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(1),
            };
            tiles[i].Click += (_, _) => Select(index);
            grid.Children.Add(tiles[i]);
        }

        label.TextChanged += (_, _) =>
        {
            if (refreshing) return;
            var text = label.Text ?? "";
            if (text == SlotAt(selected).Label) return;
            SlotAt(selected).Label = text;
            Paint(selected);
            Edited();
        };

        foreach (var hex in Palette)
        {
            var swatch = new Button
            {
                Classes = { "swatch" },
                Width = 30,
                Height = 30,
                Margin = new Thickness(0, 0, 6, 6),
                Background = new SolidColorBrush(Color.Parse(hex)),
            };
            swatch.Click += (_, _) =>
            {
                hexBox.Text = hex;
                SlotAt(selected).Color = hex;
                Paint(selected);
                Edited();
            };
            colors.Children.Add(swatch);
        }

        hexBox.TextChanged += (_, _) =>
        {
            if (refreshing) return;
            var raw = (hexBox.Text ?? "").Trim();
            if (raw.Length == 7 && raw[0] == '#' && Color.TryParse(raw, out _))
            {
                SlotAt(selected).Color = raw.ToUpperInvariant();
                Paint(selected);
                Edited();
            }
        };

        editor.Changed += () => { if (!refreshing) Edited(); };
        RefreshProfileList();
        _refreshDeckTab = RefreshProfileList;
        _selectDeckView = (profileKey, page) =>
        {
            int idx = -1;
            if (!string.IsNullOrWhiteSpace(profileKey) && profileKey != "__default__")
            {
                idx = _config.Profiles.FindIndex(p =>
                    (string.IsNullOrWhiteSpace(p.Name) ? "Unnamed" : p.Name) == profileKey);
            }

            editingProfileIndex = idx;
            editingPage = Math.Clamp(page, 0, DeckPages - 1);
            refreshing = true;
            pageBox.SelectedIndex = editingPage;
            refreshing = false;
            RefreshProfileList();
        };

        var topBar = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { profileBox, pageBox, addProfileBtn, delProfileBtn },
                },
                profileMetaRow,
            },
        };

        var leftCol = new DockPanel();
        DockPanel.SetDock(topBar, Dock.Top);
        leftCol.Children.Add(topBar);
        leftCol.Children.Add(grid);

        return TwoColumns(leftCol, new StackPanel { Spacing = 8, Children = { heading, label, colors, hexBox, editor } });
    }
    private Control BuildButtonsTab()
    {
        var buttons = Enum.GetValues<PhysicalButton>();
        var list = new ListBox();
        var heading = new TextBlock { Classes = { "heading" } };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.65, FontSize = 12 };
        var editor = new ActionEditor();
        var items = new ListBoxItem[buttons.Length];

        string Describe(PhysicalButton button)
        {
            var action = _config.Buttons[button];
            var value = action.Value.ReplaceLineEndings(" / ");
            if (value.Length > 40) value = value[..40] + "...";
            return action.Type == ActionType.None ? $"{button}:  nothing" : $"{button}:  {value}";
        }

        for (var i = 0; i < buttons.Length; i++) items[i] = new ListBoxItem { Content = Describe(buttons[i]) };
        list.ItemsSource = items;

        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            var button = buttons[list.SelectedIndex];
            heading.Text = $"{button} button";
            note.Text = button switch
            {
                PhysicalButton.ZL or PhysicalButton.ZR => "Only on New 3DS and New 2DS models.",
                PhysicalButton.Start or PhysicalButton.Select => "Holding START and SELECT together quits the 3DS app.",
                _ => "",
            };
            editor.Load(_config.Buttons[button]);
        };
        editor.Changed += () =>
        {
            if (list.SelectedIndex < 0) return;
            items[list.SelectedIndex].Content = Describe(buttons[list.SelectedIndex]);
            Edited();
        };
        list.SelectedIndex = 0;

        return TwoColumns(list, new StackPanel { Spacing = 8, Children = { heading, note, editor } });
    }

    private Control BuildControllerTab()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = OperatingSystem.IsMacOS() ? "Ready (macOS keyboard/mouse mode). On the console tap Deck, then Controller." : !OperatingSystem.IsWindows()
                ? "Controller mode is only available on Windows and macOS." : ViGEmGamepad.IsDriverAvailable()
                    ? "Ready. On the console tap Deck, then Controller. Games see an Xbox 360 controller."
                        : $"Controller mode needs the ViGEmBus driver. Install it from {ViGEmGamepad.DriverUrl} and restart this app.",
        });

        if (OperatingSystem.IsWindows() && !ViGEmGamepad.IsDriverAvailable())
        {
            var installBtn = new Button { Content = "Install ViGEmBus Driver" };
            installBtn.Click += async (_, _) =>
            {
                installBtn.IsEnabled = false;
                installBtn.Content = "Downloading & installing...";
                try
                {
                    if (await InstallViGEmBusAsync())
                    {
                        await RestartAppAsync();
                        return;
                    }

                        installBtn.Content = "Installation cancelled or failed";
                        installBtn.IsEnabled = true;
                    }
                catch (Exception ex)
                {
                    ShowProblem($"ViGEmBus install failed: {ex.Message}");
                    installBtn.Content = "Install ViGEmBus Driver";
                    installBtn.IsEnabled = true;
                }
            };
            panel.Children.Add(installBtn);
        }

        if ((_windowsGamepad?.Dsu ?? _macGamepad) is { } dsu)
        {
            var dsuStatus = new TextBlock { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var calibrateBtn = new Button { Content = "Zero / Calibrate Gyro" };
            calibrateBtn.Click += (_, _) =>
            {
                _controller?.CalibrateGyro();
                calibrateBtn.Content = "Gyro Zeroed";
            };

            void UpdateDsu()
            {
                if (!dsu.IsListening)
                    dsuStatus.Text = "DSU (port 26760): Inactive — switch to Controller mode on 3DS";
                else if (dsu.ActiveClientAddress is { } addr)
                    dsuStatus.Text = $"DSU (port 26760): Connected ({addr})";
                else
                    dsuStatus.Text = "DSU (port 26760): Listening — waiting for Dolphin / emulator...";
            }

            _dsuTimer.Tick += (_, _) => UpdateDsu();
            UpdateDsu();
            _dsuTimer.Start();

            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children = { dsuStatus, calibrateBtn },
            });
        }

        var ctrl = _config.Controller;
        var dzText = new TextBlock { Text = $"Stick deadzone: {ctrl.StickDeadzone:0}" };
        var dzSlider = new Slider { Minimum = 0, Maximum = 40, Value = ctrl.StickDeadzone, Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        dzSlider.ValueChanged += (_, e) =>
        {
            ctrl.StickDeadzone = Math.Round(e.NewValue);
            dzText.Text = $"Stick deadzone: {ctrl.StickDeadzone:0}";
            Edited();
        };

        var gyroText = new TextBlock { Text = $"Gyro sensitivity: {ctrl.GyroSensitivity:0.0}x" };
        var gyroSlider = new Slider { Minimum = 0.2, Maximum = 2.5, Value = ctrl.GyroSensitivity, Width = 320, HorizontalAlignment = HorizontalAlignment.Left };
        gyroSlider.ValueChanged += (_, e) =>
        {
            ctrl.GyroSensitivity = Math.Round(e.NewValue, 1);
            gyroText.Text = $"Gyro sensitivity: {ctrl.GyroSensitivity:0.0}x";
            Edited();
        };

        panel.Children.Add(new StackPanel { Children = { dzText, dzSlider } });
        panel.Children.Add(new StackPanel { Children = { gyroText, gyroSlider } });

        var boxes = new Dictionary<PhysicalButton, ComboBox>();
        var rows = new UniformGrid { Columns = 2, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var button in Enum.GetValues<PhysicalButton>())
        {
            var box = new ComboBox { ItemsSource = Enum.GetValues<PadControl>(), SelectedItem = _config.Gamepad[button], Width = 130 };
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedItem is not PadControl control || control == _config.Gamepad[button]) return;
                _config.Gamepad[button] = control;
                Edited();
            };
            boxes[button] = box;
            rows.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 32, 6),
                Children = { new TextBlock { Text = button.ToString(), Width = 70, VerticalAlignment = VerticalAlignment.Center }, box },
            });
        }

        var letters = new CheckBox { Content = "Match button letters instead of positions" };
        var triggers = new CheckBox { Content = "L and R are the triggers (handy on 3DS and 2DS, which have no ZL/ZR)" };
        letters.IsChecked = _config.Gamepad[PhysicalButton.A] == PadControl.A;
        triggers.IsChecked = _config.Gamepad[PhysicalButton.L] == PadControl.LT;

        void ApplyPreset()
        {
            var preset = GamepadMapping.Create(letters.IsChecked == true, triggers.IsChecked == true);
            foreach (var (button, control) in preset)
            {
                _config.Gamepad[button] = control;
                boxes[button].SelectedItem = control;
            }

            Edited();
        }

        letters.IsCheckedChanged += (_, _) => ApplyPreset();
        triggers.IsCheckedChanged += (_, _) => ApplyPreset();

        panel.Children.Add(letters);
        panel.Children.Add(triggers);
        panel.Children.Add(rows);
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.65,
            Text = "Circle Pad is the left stick. The right stick is the touchscreen, or the C-Stick on New models. " +
                   "The touchscreen also has LT, RT, LB, RB, L3, R3 and Guide.",
        });
        return Card(new ScrollViewer { Content = panel });
    }

    private Control BuildSettingsTab()
    {
        var pointer = _config.Pointer;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Left };

        void AddSlider(string name, double min, double max, double value, Action<double> set)
        {
            var text = new TextBlock { Text = $"{name}: {value:0.0}" };
            var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
            slider.ValueChanged += (_, e) =>
            {
                set(e.NewValue);
                text.Text = $"{name}: {e.NewValue:0.0}";
                Edited();
            };
            panel.Children.Add(new StackPanel { Children = { text, slider } });
        }

        void AddCheck(string name, bool value, Action<bool> set)
        {
            var box = new CheckBox { Content = name, IsChecked = value };
            box.IsCheckedChanged += (_, _) =>
            {
                set(box.IsChecked == true);
                Edited();
            };
            panel.Children.Add(box);
        }

        void AddStick(string name, StickMode value, Action<StickMode> set)
        {
            var box = new ComboBox { ItemsSource = Enum.GetValues<StickMode>(), SelectedItem = value, Width = 160 };
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedItem is not StickMode mode) return;
                set(mode);
                Edited();
            };
            panel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children = { new TextBlock { Text = name, Width = 190, VerticalAlignment = VerticalAlignment.Center }, box },
            });
        }

        AddSlider("Pointer speed", 0.5, 6, pointer.Sensitivity, v => pointer.Sensitivity = v);
        AddSlider("Acceleration", 0, 2, pointer.Acceleration, v => pointer.Acceleration = v);
        AddSlider("Scroll speed", 0.2, 4, pointer.ScrollSpeed, v => pointer.ScrollSpeed = v);
        AddSlider("Stick speed", 0.2, 3, pointer.StickSpeed, v => pointer.StickSpeed = v);
        AddCheck("Tap to click (tap, then touch and drag to drag)", pointer.TapToClick, v => pointer.TapToClick = v);
        AddCheck("Natural scrolling (content follows the stylus)", pointer.NaturalScroll, v => pointer.NaturalScroll = v);
        AddStick("Circle Pad", pointer.CirclePad, v => pointer.CirclePad = v);
        AddStick("C-Stick (New models)", pointer.CStick, v => pointer.CStick = v);

        var forget = new Button { Content = "Unpair all consoles" };
        var openConfig = new Button { Content = "Open config folder" };
        openConfig.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(JsonFile.DefaultDirectory);
                if (OperatingSystem.IsMacOS())
                    Process.Start(new ProcessStartInfo("open", JsonFile.DefaultDirectory) { UseShellExecute = false });
                else if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo("explorer.exe", JsonFile.DefaultDirectory) { UseShellExecute = true });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                ShowProblem($"Could not open folder: {e.Message}");
            }
        };
        var themeBox = new ComboBox
        {
            ItemsSource = new[] { "System", "Light", "Dark" },
            SelectedItem = _config.Theme,
            Width = 160,
        };
        themeBox.SelectionChanged += (_, _) =>
        {
            if (themeBox.SelectedItem is not string mode || mode == _config.Theme) return;
            _config.Theme = mode;
            ApplyTheme();
            Edited();
        };
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { new TextBlock { Text = "Appearance", Width = 190, VerticalAlignment = VerticalAlignment.Center }, themeBox },
        });

        forget.Click += (_, _) =>
        {
            try
            {
                _pairing.ForgetAll();
                _server?.DisconnectClient();
                forget.Content = "All consoles unpaired";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ShowProblem($"Could not save: {e.Message}");
            }
        };
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { openConfig, forget },
        });

        return Card(new ScrollViewer { Content = panel });
    }
}
