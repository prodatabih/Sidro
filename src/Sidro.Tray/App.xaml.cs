using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Sidro.Api;
using Sidro.Api.Security;
using Sidro.Api.Services;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Data.Models;
using Sidro.Tray.Services;
using Sidro.Tray.Windows;
using Sidro.Vault;
using Forms = System.Windows.Forms;

namespace Sidro.Tray;

public partial class App : System.Windows.Application
{
    private const string ListenUrl = "http://127.0.0.1:5180";
    private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "Sidro";

    private Mutex? _singleInstanceMutex;
    private WebApplication? _webApp;
    private Task? _webAppTask;
    private Forms.NotifyIcon? _notifyIcon;
    private GlobalHotkeyManager? _hotkeyManager;
    private QuickCaptureWindow? _quickCapture;
    private DropZoneWindow? _dropZone;
    private ToastWindow? _toast;
    private VaultSession? _vaultSession;
    private SecureClipboardHelper? _secureClipboard;
    private VaultWindow? _vaultWindow;
    private Forms.ToolStripMenuItem? _captureMenuItem;
    private Forms.ToolStripMenuItem? _dropZoneMenuItem;
    private Forms.ToolStripMenuItem? _autoStartMenuItem;

    private sealed class TrayHotkeyRebindHandler(Func<string, HotkeyApplyResult> applyFunc) : IHotkeyRebindHandler
    {
        public HotkeyApplyResult TryApplyHotkey(string requestedHotkey) => applyFunc(requestedHotkey);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Sidro_v3_SingleInstance_Mutex", out var isFirstInstance);
        if (!isFirstInstance)
        {
            System.Windows.MessageBox.Show(
                "Sidro je već pokrenut u donjem desnom uglu (system tray).",
                "Sidro",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            var dataDir = SidroDataOptions.GetDefaultDataDirectory();
            var localKey = WindowsKeyStore.LoadOrCreateProtectedLocalKey(dataDir);

            var config = new SidroHostConfig
            {
                ListenUrl = ListenUrl,
                DataDirectory = dataDir,
                WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
                TessdataDirectory = Path.Combine(AppContext.BaseDirectory, "tessdata"),
                FixedLocalApiKey = localKey,
                RequireHostValidation = true,
                EnableWatchedFolder = true,
                EnableOcrWorker = true,
                HotkeyRebindHandler = new TrayHotkeyRebindHandler(ApplyHotkeyFromApi)
            };

            _webApp = SidroApiHost.Build(e.Args, config);
            _webAppTask = _webApp.StartAsync();

            var vaultStore = _webApp.Services.GetRequiredService<VaultStore>();
            _vaultSession = new VaultSession(vaultStore, "tray");
            _secureClipboard = new SecureClipboardHelper();
            _vaultWindow = new VaultWindow(_vaultSession, _secureClipboard, RecordVaultUnlockAudit);

            _toast = new ToastWindow();
            _quickCapture = new QuickCaptureWindow(HandleQuickCaptureAsync, HandleDropPayloadsAsync);
            _dropZone = new DropZoneWindow(
                HandleDropPayloadsAsync,
                OpenWebUi,
                () => _quickCapture?.OpenCentered(),
                () => OpenVault(focusNewEntry: false),
                OpenWatchedFolder,
                () =>
                {
                    _dropZone?.Hide();
                    if (_dropZoneMenuItem != null) _dropZoneMenuItem.Checked = false;
                },
                () => Shutdown());

            InitializeTrayIcon();
            InitializeHotkey();

            _dropZone.Show();
            var activeKey = _hotkeyManager?.ActiveHotkey ?? "Ctrl+Alt+Space";
            _toast.ShowMessage($"Sidro je spreman ({activeKey} za brzi unos)", 2600);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Greška pri pokretanju Sidra:\n{ex.Message}",
                "Sidro — greška",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var openItem = new Forms.ToolStripMenuItem("Otvori Sidro");
        openItem.Font = new Font(openItem.Font, System.Drawing.FontStyle.Bold);
        openItem.Click += (_, _) => OpenWebUi();
        menu.Items.Add(openItem);

        _captureMenuItem = new Forms.ToolStripMenuItem("Brzi unos (Ctrl+Alt+Space)");
        _captureMenuItem.Click += (_, _) => Dispatcher.Invoke(() => _quickCapture?.OpenCentered());
        menu.Items.Add(_captureMenuItem);

        var vaultItem = new Forms.ToolStripMenuItem("Otvori Sef");
        vaultItem.Click += (_, _) => OpenVault(focusNewEntry: false);
        menu.Items.Add(vaultItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        _dropZoneMenuItem = new Forms.ToolStripMenuItem("Prikaži Drop-zonu")
        {
            CheckOnClick = true,
            Checked = true
        };
        _dropZoneMenuItem.Click += (_, _) =>
        {
            Dispatcher.Invoke(() =>
            {
                if (_dropZone == null) return;
                if (_dropZoneMenuItem.Checked) _dropZone.Show();
                else _dropZone.Hide();
            });
        };
        menu.Items.Add(_dropZoneMenuItem);

        var folderItem = new Forms.ToolStripMenuItem("Otvori nadzirani folder");
        folderItem.Click += (_, _) => OpenWatchedFolder();
        menu.Items.Add(folderItem);

        _autoStartMenuItem = new Forms.ToolStripMenuItem("Pokreni sa Windowsom")
        {
            CheckOnClick = true,
            Checked = IsAutoStartEnabled()
        };
        _autoStartMenuItem.Click += (_, _) => ToggleAutoStart(_autoStartMenuItem.Checked);
        menu.Items.Add(_autoStartMenuItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("Izlaz");
        exitItem.Click += (_, _) => Shutdown();
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = CreateAnchorIcon(),
            Text = "Sidro v3 — Brzi unos i obaveze",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenWebUi();
    }

    private void InitializeHotkey()
    {
        _hotkeyManager = new GlobalHotkeyManager();
        _hotkeyManager.HotkeyPressed += () => Dispatcher.Invoke(() => _quickCapture?.OpenCentered());

        var hotkeySpec = "Ctrl+Alt+Space";
        try
        {
            using var scope = _webApp!.Services.CreateScope();
            var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
            var settings = refs.GetSettingsAsync().GetAwaiter().GetResult();
            if (settings.TryGetValue("hotkey", out var saved) && !string.IsNullOrWhiteSpace(saved))
            {
                hotkeySpec = saved;
            }
        }
        catch
        {
            // Use default hotkey
        }

        var reg = _hotkeyManager.TryRegister(hotkeySpec);
        SyncHotkeyLabels(_hotkeyManager.ActiveHotkey);

        if (!reg.Success)
        {
            _notifyIcon?.ShowBalloonTip(
                4500,
                "Sidro — zauzeta prečica",
                reg.ErrorMessage ?? $"Prečica {hotkeySpec} je zauzeta drugim programom. Promijeni je u Postavkama.",
                Forms.ToolTipIcon.Warning);
        }
    }

    private HotkeyApplyResult ApplyHotkeyFromApi(string requestedHotkey)
    {
        return Dispatcher.Invoke(() =>
        {
            if (_hotkeyManager == null)
            {
                return new HotkeyApplyResult(true, false, requestedHotkey, "Upravljač prečica još nije spreman.");
            }

            var reg = _hotkeyManager.TryRegister(requestedHotkey);
            SyncHotkeyLabels(_hotkeyManager.ActiveHotkey);

            if (reg.Success)
            {
                _toast?.ShowMessage($"Aktivna prečica: {reg.NormalizedHotkey}", 1800);
                return new HotkeyApplyResult(true, true, reg.NormalizedHotkey, null);
            }

            return new HotkeyApplyResult(true, false, _hotkeyManager.ActiveHotkey, reg.ErrorMessage);
        });
    }

    private void SyncHotkeyLabels(string activeHotkey)
    {
        if (_captureMenuItem != null)
            _captureMenuItem.Text = $"Brzi unos ({activeHotkey})";
        _dropZone?.UpdateHotkeyLabel(activeHotkey);
    }

    private void OpenVault(bool focusNewEntry)
    {
        Dispatcher.Invoke(async () =>
        {
            if (_vaultWindow != null)
            {
                await _vaultWindow.OpenAsync(focusNewEntry);
            }
        });
    }

    private void RecordVaultUnlockAudit()
    {
        if (_webApp == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _webApp.Services.CreateScope();
                var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
                await refs.WriteAuditAsync("vault_unlock", "tray", null, null);
            }
            catch
            {
                // Ignore audit errors on background thread
            }
        });
    }

    private async Task HandleQuickCaptureAsync(string rawLine)
    {
        if (_webApp == null) return;

        // Intercept !sef before parser/DB so no secret ever touches QuickCaptureParser, sidro.db, or logs
        if (ContainsVaultToken(rawLine))
        {
            OpenVault(focusNewEntry: true);
            return;
        }

        try
        {
            using var scope = _webApp.Services.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ItemRepository>();
            var (_, openVault) = await repo.CreateAsync(new CreateItemInput(
                RawLine: rawLine,
                Title: null,
                Body: null,
                ParentId: null,
                StatusId: null,
                Priority: null,
                DueOn: null,
                DueTime: null,
                CategoryIds: null,
                IsPrivate: false,
                SourceType: SourceTypes.Manual,
                SourceApp: SourceApps.Tray));

            Dispatcher.Invoke(() =>
            {
                if (openVault)
                    OpenVault(focusNewEntry: true);
                else
                    _toast?.ShowMessage("Sačuvano", 1300);
            });
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => _toast?.ShowMessage($"Greška: {ex.Message}", 2600));
        }
    }

    private static bool ContainsVaultToken(string rawLine)
    {
        var tokens = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => string.Equals(t, "!sef", StringComparison.OrdinalIgnoreCase));
    }

    private async Task HandleDropPayloadsAsync(List<DroppedPayload> payloads, bool isPrivate)
    {
        if (_webApp == null || payloads.Count == 0) return;

        var created = 0;
        var duplicates = 0;
        var attachments = 0;
        string? lastError = null;

        using var scope = _webApp.Services.CreateScope();
        var ingest = scope.ServiceProvider.GetRequiredService<IngestService>();

        foreach (var p in payloads)
        {
            var outcome = await ingest.IngestFileAsync(p.Content, p.FileName, p.SourceApp, isPrivate);
            if (!outcome.Success)
            {
                lastError = outcome.ErrorMessage;
                continue;
            }

            if (outcome.Result!.Duplicate)
                duplicates++;
            else
                created++;

            attachments += outcome.Result.AttachmentsAdded;
        }

        Dispatcher.Invoke(() =>
        {
            if (created > 0)
            {
                var attPart = attachments > 0 ? $" + {attachments} {(attachments == 1 ? "prilog" : "priloga")}" : "";
                var privPart = isPrivate ? " (privatno)" : "";
                var msg = created == 1
                    ? $"Mail/fajl učitan{attPart}{privPart}"
                    : $"Učitano {created} stavki{attPart}{privPart}";
                _toast?.ShowMessage(msg, 1800);
            }
            else if (duplicates > 0 && attachments > 0)
            {
                _toast?.ShowMessage($"Dodano {attachments} {(attachments == 1 ? "prilog" : "priloga")} na postojeći mail", 1800);
            }
            else if (duplicates > 0)
            {
                _toast?.ShowMessage("Već postoji u Sidru", 1500);
            }
            else if (lastError != null)
            {
                _toast?.ShowMessage(lastError, 2800);
            }
        });
    }

    private void OpenWebUi()
    {
        if (_webApp == null) return;
        var auth = _webApp.Services.GetRequiredService<SidroAuthService>();
        var code = auth.IssueOneTimeCode(TimeSpan.FromMinutes(2));
        var url = $"{ListenUrl}/?code={code}";

        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private void OpenWatchedFolder()
    {
        try
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Sidro Inbox");

            if (_webApp != null)
            {
                using var scope = _webApp.Services.CreateScope();
                var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
                var settings = refs.GetSettingsAsync().GetAwaiter().GetResult();
                if (settings.TryGetValue("watched_folder", out var configured) && !string.IsNullOrWhiteSpace(configured))
                {
                    folder = configured;
                }
            }

            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _toast?.ShowMessage($"Nije moguće otvoriti folder: {ex.Message}", 2400);
        }
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, false);
            return key?.GetValue(StartupValueName) is string v && !string.IsNullOrWhiteSpace(v);
        }
        catch
        {
            return false;
        }
    }

    private static void ToggleAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegKey, true);
            if (key == null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, false);
            }
        }
        catch
        {
            // Ignore registry permission issues
        }
    }

    private static Icon CreateAnchorIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bgBrush = new SolidBrush(Color.FromArgb(15, 118, 110));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var pen = new Pen(Color.White, 2.4f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round
            };
            g.DrawEllipse(pen, 13, 6, 6, 6);
            g.DrawLine(pen, 16, 12, 16, 24);
            g.DrawLine(pen, 11, 15, 21, 15);
            g.DrawArc(pen, 9, 15, 14, 10, 0, 180);
        }
        var hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _hotkeyManager?.Dispose();
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        _vaultWindow?.ForceClose();
        _vaultSession?.Dispose();
        _secureClipboard?.Dispose();
        _dropZone?.Close();
        _quickCapture?.Close();
        _toast?.Close();

        if (_webApp != null)
        {
            try
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _webApp.StopAsync(stopCts.Token);
                await _webApp.DisposeAsync();
            }
            catch
            {
                // Ignore shutdown errors
            }
        }

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
