using System;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InvokersRu.Gui;

// Optional background mode: the patcher starts with Windows, waits in the notification area and keeps the
// Russian language in place. It only repeats what the player already chose with the main button: it
// re-applies the translation after an official game update or installs a newer signed translation,
// never a first install, never a recovery, and never while the game or launcher is open.
internal sealed partial class MainForm
{
    private const string AutoUpdateSettingName = "AutoUpdate";
    private const string AutoUpdateOfferedSettingName = "AutoUpdateOffered";
    private const string LastOnlineCheckSettingName = "LastAutoCheckUtc";
    private const string GameStampSettingName = "AutoGameFilesStamp";
    private const string NotifiedPatcherSettingName = "NotifiedPatcherVersion";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "InvokersRu";
    private static readonly TimeSpan OnlineCheckInterval = TimeSpan.FromDays(3);
    private static readonly TimeSpan AwaitingTranslationCheckInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan AutoTickInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FirstTrayTickDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GameFilesSettleTime = TimeSpan.FromMinutes(2);

    private bool _allowVisible;
    private bool _exitRequested;
    private bool _trayHintShown;
    private bool _autoUpdateEnabled;
    private bool _autoRunning;
    private bool _autoPending;
    private bool _awaitingTranslation;
    private int _userFlows; // > 0 while a player-started workflow (including its dialogs) is open
    private DateTimeOffset _onlineRetryAfter = DateTimeOffset.MinValue;
    private static readonly TimeSpan FailedOnlineRetryDelay = TimeSpan.FromHours(1);
    private NotifyIcon? _tray;
    private System.Windows.Forms.Timer? _autoTimer;

    private CardPanel CreateAutoUpdateCard(out CheckBox checkBox)
    {
        var card = NewCard();
        var layout = VerticalLayout();
        layout.Controls.Add(FlowText("АВТООБНОВЛЕНИЕ", Theme.Muted, bold: true));
        checkBox = new CheckBox
        {
            Name = "AutoUpdateToggle", Text = "Обновлять русский язык автоматически",
            AutoSize = true, Dock = DockStyle.Top, ForeColor = Theme.Text, BackColor = Theme.Card,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6),
            UseMnemonic = false
        };
        layout.Controls.Add(checkBox);
        layout.Controls.Add(FlowText(
            "Программа будет запускаться вместе с Windows и тихо ждать рядом с часами. Раз в несколько дней она "
            + "проверит, вышел ли новый перевод, а после обновления игры сама вернёт русский язык. Она ничего не "
            + "делает, пока открыта игра или лаунчер.", Theme.Muted));
        card.Controls.Add(layout);
        return card;
    }

    private void InitializeAutoUpdate(bool startInTray)
    {
        _allowVisible = !startInTray;
        _autoUpdateEnabled = ReadSetting(AutoUpdateSettingName) == "1";
        _autoUpdateBox.Checked = _autoUpdateEnabled;
        _autoUpdateBox.CheckedChanged += (_, _) => SetAutoUpdate(_autoUpdateBox.Checked, announce: true);
        _autoTimer = new System.Windows.Forms.Timer { Interval = (int)AutoTickInterval.TotalMilliseconds };
        _autoTimer.Tick += async (_, _) => await AutoTickAsync(manual: false);
        if (_autoUpdateEnabled)
        {
            RegisterAutostart(); // Keeps the autostart entry pointing at this EXE after a reinstall.
            EnsureTray();
            _autoTimer.Start();
        }

        if (startInTray && !_autoUpdateEnabled)
        {
            // A leftover autostart entry: never sit invisibly without an icon. Remove it and exit.
            UnregisterAutostart();
            _exitRequested = true;
            HandleCreated += (_, _) => BeginInvoke(new Action(Close));
        }
        else if (startInTray)
        {
            // Let Windows finish starting before the first check.
            var first = new System.Windows.Forms.Timer { Interval = (int)FirstTrayTickDelay.TotalMilliseconds };
            first.Tick += async (_, _) =>
            {
                first.Stop();
                first.Dispose();
                StartStaleDownloadCleanup();
                await AutoTickAsync(manual: false, startup: true);
            };
            first.Start();
        }
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && !_allowVisible)
        {
            value = false;
            if (!IsHandleCreated) CreateHandle();
        }

        base.SetVisibleCore(value);
    }

    internal void ShowFromTray()
    {
        _allowVisible = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    private void SetAutoUpdate(bool enabled, bool announce)
    {
        if (enabled == _autoUpdateEnabled) return;
        _autoUpdateEnabled = enabled;
        WriteSetting(AutoUpdateSettingName, enabled ? "1" : "0");
        WriteSetting(AutoUpdateOfferedSettingName, "1");
        if (_autoUpdateBox.Checked != enabled) _autoUpdateBox.Checked = enabled;
        if (enabled)
        {
            RegisterAutostart();
            EnsureTray();
            _autoTimer?.Start();
            // The player is looking at a fresh result; the next online check is due in a few days.
            WriteSetting(LastOnlineCheckSettingName, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            WriteSetting(GameStampSettingName, GameFilesStamp() ?? string.Empty);
            if (announce)
                ShowBalloon("Автообновление включено", "Программа будет ждать рядом с часами Windows и сама обновлять русский язык.");
            AppendLog("Автообновление включено: проверка перевода раз в несколько дней и после обновления игры.");
        }
        else
        {
            UnregisterAutostart();
            _autoTimer?.Stop();
            _autoPending = false;
            if (_tray != null) _tray.Visible = false;
            AppendLog("Автообновление выключено.");
        }
    }

    // After the first successful install, ask once whether the patcher should keep the language updated.
    private void OfferAutoUpdateOnce()
    {
        if (_autoUpdateEnabled || ReadSetting(AutoUpdateOfferedSettingName) == "1") return;
        WriteSetting(AutoUpdateOfferedSettingName, "1");
        DialogResult answer = MessageBox.Show(this,
            "Когда игра обновляется, она возвращает свой язык, и русский пропадает.\n\n"
            + "Включить автообновление? Программа будет запускаться вместе с Windows, тихо ждать рядом с часами "
            + "и сама возвращать русский язык, когда игра закрыта. Выключить можно в окне программы.",
            "Автообновление", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
        if (answer == DialogResult.Yes) SetAutoUpdate(true, announce: true);
    }

    // startup: the first tick after Windows starts always looks at the game locally, because the pending
    // "update when the game closes" state lives in memory only.
    private async Task AutoTickAsync(bool manual, bool startup = false)
    {
        if (!_autoUpdateEnabled || _busy || _autoRunning || _userFlows > 0) return;
        _autoRunning = true;
        try
        {
            string? stamp = GameFilesStamp();
            bool gameChanged = stamp != null && !string.Equals(stamp, ReadSetting(GameStampSettingName), StringComparison.Ordinal);
            // The launcher may still be writing the language files; look again on the next tick.
            if (gameChanged && !manual && GameFilesChangedRecently()) return;
            TimeSpan interval = _awaitingTranslation ? AwaitingTranslationCheckInterval : OnlineCheckInterval;
            bool onlineDue = !DateTimeOffset.TryParse(ReadSetting(LastOnlineCheckSettingName), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out DateTimeOffset lastOnline)
                || DateTimeOffset.UtcNow - lastOnline >= interval
                || lastOnline > DateTimeOffset.UtcNow.AddDays(1);
            onlineDue = (onlineDue && DateTimeOffset.UtcNow >= _onlineRetryAfter) || manual;
            if (!onlineDue && !gameChanged && !_autoPending && !startup) return;

            if (onlineDue) await NotifyPatcherUpdateQuietlyAsync();
            AppendLog(gameChanged ? "Автообновление: файлы игры изменились, проверяем русский язык."
                : _autoPending ? "Автообновление: проверяем, закрыта ли игра."
                : "Автообновление: плановая проверка свежего перевода.");
            await CheckAsync(showFailureDialog: false, refreshChannel: onlineDue || gameChanged);
            CliPlanResult? plan = _lastPlan;
            if (plan == null) return; // Local failure: the next tick tries again.
            if (onlineDue && _lastRefreshSucceeded)
                WriteSetting(LastOnlineCheckSettingName, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            else if (onlineDue)
                _onlineRetryAfter = DateTimeOffset.UtcNow + FailedOnlineRetryDelay; // No internet: try again soon, not in days.
            if (gameChanged && plan.HasMixedLanguageVersions)
                ShowBalloon("Игра обновилась", "Чтобы вернуть русский язык, один раз откройте игру на English, потом снова на «Українська».");

            bool wanted = WantsAutomaticUpdate(plan);
            _awaitingTranslation = plan.Status == "PatchSupersededByOfficialUpdate" && !plan.CanApply && plan.ProcessConflicts.Length == 0;
            _autoPending = wanted && !plan.CanApply && plan.ProcessConflicts.Length > 0;
            if (manual && !(wanted && plan.CanApply))
                ShowBalloon(_statusBadge.Text, _autoPending
                    ? "Русский язык обновится сам, когда вы закроете игру и лаунчер."
                    : _stateLabel.Text);
            if (wanted && plan.CanApply && _autoUpdateEnabled && _userFlows == 0)
            {
                bool applied = await RunMutationAsync("cache-apply",
                    new[] { "--acknowledge-risk", RiskAcknowledgement, "--cache-root", _gameRoot },
                    InstalledDoneText, interactive: false);
                if (applied)
                    ShowBalloon("Русский язык обновлён", "Можно запускать игру.");
                else if (_lastPlan != null && WantsAutomaticUpdate(_lastPlan) && _lastPlan.ProcessConflicts.Length > 0)
                    _autoPending = true; // The game was started in the meantime; retry after it closes.
                else
                    ShowBalloon("Не получилось обновить русский язык", "Откройте программу InvokersRu и нажмите «Проверить снова».");
            }

            WriteSetting(GameStampSettingName, GameFilesStamp() ?? string.Empty);
        }
        finally
        {
            _autoRunning = false;
        }
    }

    // Only what the player already chose: keep an installed translation current. A first install,
    // a recovery or anything the plan does not allow still needs the player's own click.
    private static bool WantsAutomaticUpdate(CliPlanResult plan)
    {
        if (plan.CanRecover || plan.Status == "RecoveryRequired" || plan.ProtectionCheck.BlocksApply) return false;
        return plan.Status is "PatchSupersededByOfficialUpdate" or "PatchSupersededByCatalogUpdate"
            || (plan.IsPatched && plan.TranslationUpdateAvailable);
    }

    private async Task NotifyPatcherUpdateQuietlyAsync()
    {
        SetBusy(true, "Проверяем, нет ли новой версии программы");
        try
        {
            using var client = new PatcherUpdateClient();
            VerifiedPatcherUpdate update = await client.CheckAsync();
            Version installed = typeof(MainForm).Assembly.GetName().Version ?? new Version(0, 0, 0);
            string version = update.Version.ToString();
            if (update.Version > installed && ReadSetting(NotifiedPatcherSettingName) != version)
            {
                WriteSetting(NotifiedPatcherSettingName, version);
                AppendLog($"Доступен патчер {update.Version}. Подпись манифеста проверена.");
                ShowBalloon("Вышла новая версия программы", "Откройте InvokersRu и нажмите «Обновить программу».");
            }
        }
        catch (Exception exception) when (IsExpectedOperationException(exception)
            || exception is System.Net.Http.HttpRequestException or OperationCanceledException
            or System.Security.Cryptography.CryptographicException)
        {
            AppendLog("Автообновление: не удалось проверить новую версию программы: " + exception.Message);
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    // Size and write time of the three language files the game rewrites on an update or language switch.
    private string? GameFilesStamp()
    {
        try
        {
            var parts = new string[3];
            string[] names = { "dl_en_US.bin", "dl_uk_UA.bin", "uk_UA.bin.src" };
            for (int index = 0; index < names.Length; index++)
            {
                var file = new FileInfo(Path.Combine(_gameRoot, names[index]));
                if (!file.Exists) return null;
                parts[index] = file.Length.ToString(CultureInfo.InvariantCulture) + ":"
                    + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }

            return string.Join("|", parts);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private bool GameFilesChangedRecently()
    {
        try
        {
            DateTime threshold = DateTime.UtcNow - GameFilesSettleTime;
            foreach (string name in new[] { "dl_en_US.bin", "dl_uk_UA.bin", "uk_UA.bin.src" })
            {
                if (File.GetLastWriteTimeUtc(Path.Combine(_gameRoot, name)) > threshold) return true;
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private void EnsureTray()
    {
        if (_tray == null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть InvokersRu", null, (_, _) => ShowFromTray());
            menu.Items.Add("Проверить сейчас", null, async (_, _) =>
            {
                WriteSetting(LastOnlineCheckSettingName, string.Empty);
                await AutoTickAsync(manual: true);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выйти", null, (_, _) => ExitFromTray());
            Icon icon;
            try
            {
                icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or Win32Exception)
            {
                icon = SystemIcons.Application;
            }

            _tray = new NotifyIcon
            {
                Icon = icon, Text = "InvokersRu — русский язык для игры", ContextMenuStrip = menu
            };
            _tray.MouseClick += (_, eventArgs) =>
            {
                if (eventArgs.Button == MouseButtons.Left) ShowFromTray();
            };
            _tray.BalloonTipClicked += (_, _) => ShowFromTray();
        }

        _tray.Visible = true;
    }

    private void ShowBalloon(string title, string text)
    {
        if (_tray == null || !_tray.Visible) return;
        _tray.ShowBalloonTip(10_000, title, text, ToolTipIcon.Info);
    }

    private void ExitFromTray()
    {
        if (_busy)
        {
            ShowFromTray();
            MessageBox.Show(this, "Подождите, программа ещё работает. Выйти можно будет, когда она закончит.",
                "Подождите", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _exitRequested = true;
        Close();
    }

    // Returns true when the close should become "hide to the notification area".
    private bool HideToTrayInsteadOfClosing(FormClosingEventArgs eventArgs)
    {
        // The X button reports UserClosing; a bare WM_CLOSE reports None. Every intentional exit sets
        // _exitRequested, and Windows shutdown or Task Manager arrive with their own reasons.
        if (!_autoUpdateEnabled || _exitRequested
            || eventArgs.CloseReason is not (CloseReason.UserClosing or CloseReason.None)) return false;
        eventArgs.Cancel = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            ShowBalloon("InvokersRu работает рядом с часами", "Русский язык будет обновляться сам. Чтобы выйти, нажмите на значок правой кнопкой.");
        }

        return true;
    }

    private void RegisterAutostart()
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key.SetValue(RunValueName, $"\"{Application.ExecutablePath}\" {Program.TrayArgument}", RegistryValueKind.String);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            AppendLog("Не удалось добавить программу в автозапуск Windows: " + exception.Message);
        }
    }

    private static void UnregisterAutostart()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            // Nothing else to do: the autostart entry is optional.
        }
    }

    private static string? ReadSetting(string name)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsRegistryPath, writable: false);
            return key?.GetValue(name) as string;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static void WriteSetting(string name, string value)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsRegistryPath, writable: true);
            key.SetValue(name, value, RegistryValueKind.String);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            // Optional preference; the current session keeps working.
        }
    }
}
