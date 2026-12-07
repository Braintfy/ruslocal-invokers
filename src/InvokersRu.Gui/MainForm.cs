using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InvokersRu.Gui;

internal sealed partial class MainForm : Form
{
    private const string RiskAcknowledgement = "I_ACCEPT_LOCAL_MODIFICATION";
    private const string SettingsRegistryPath = @"Software\InvokersRu";
    private const string CacheRootSettingName = "RuntimeCacheRoot";
    private const string InstalledDoneText = "Готово! Запускайте игру как обычно. Не меняйте язык в настройках игры, "
        + "иначе русский пропадёт (тогда просто откройте эту программу ещё раз и нажмите кнопку).";
    private const string SupportHint = "Нажмите «Скопировать для поддержки» и отправьте текст автору.";
    private const string SupportIfStuck = "Если не помогло, нажмите «Скопировать для поддержки» и отправьте текст автору.";
    private const string MixedLanguageSummary = "Игра обновилась, но английский язык в ней остался от прошлой версии. "
        + "Игра скачивает только тот язык, который выбран в настройках, а программе нужны оба языка одной версии.";
    private const string MixedLanguageSteps = "1. Откройте игру, выберите в настройках English и дождитесь главного меню.\n"
        + "2. Снова выберите «Українська» и дождитесь главного меню.\n"
        + "3. Закройте игру и окно запуска (лаунчер) и нажмите «Проверить снова».\n"
        + "Это нужно один раз после обновления игры.";
    private const string CloseGameHint = "Закройте игру и окно запуска (лаунчер), потом нажмите «Проверить снова».";

    private readonly CliRunner _cli = new();
    private string _gameRoot;
    private readonly Label _pathLabel;
    private readonly Label _versionLabel;
    private readonly Label _stateLabel;
    private readonly Label _statusBadge;
    private readonly Label _noticeLabel;
    private readonly Label _preparation;
    private readonly ActionButton _preparationToggle;
    private readonly RichTextBox _log;
    private readonly ActionButton _checkButton;
    private readonly ActionButton _applyButton;
    private readonly ActionButton _restoreButton;
    private readonly Button _browseButton;
    private readonly Label _busyLabel;
    private readonly ProgressBar _operationProgress;
    private readonly Label _operationHint;
    private readonly System.Windows.Forms.Timer _busyTimer;
    private readonly Stopwatch _operationClock = new();
    private string _busyStage = string.Empty;
    private string _idleStatus = "Сейчас проверим игру";
    private int? _downloadPercent;
    private bool _mutationBusy;
    private readonly Button _updatePatcherButton;
    private VerifiedPatcherInstaller? _pendingInstaller;
    private CliPlanResult? _lastPlan;
    private bool _busy;
    private bool _lastRefreshSucceeded;
    private readonly CheckBox _autoUpdateBox;

    public MainForm()
        : this(startInTray: false)
    {
    }

    public MainForm(bool startInTray)
    {
        _gameRoot = LoadSavedCacheRoot();
        Text = "InvokersRu — русский язык для Titan Legacy";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(920, 780);
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);

        var shell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0)
        };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Background };
        var root = VerticalLayout();
        root.Padding = new Padding(18, 14, 18, 0);
        scroll.Controls.Add(root);
        shell.Controls.Add(scroll, 0, 0);
        Controls.Add(shell);
        root.Controls.Add(CreateHeader(out _updatePatcherButton));

        var gameCard = CreateGameCard(out _pathLabel, out _versionLabel, out _stateLabel, out _statusBadge, out _browseButton);
        root.Controls.Add(gameCard);

        var helpCard = NewCard();
        var help = VerticalLayout();
        help.Controls.Add(FlowText("ЧТО СДЕЛАТЬ СЕЙЧАС", Theme.Muted, bold: true));
        _noticeLabel = FlowText("Подождите немного: программа смотрит, что уже есть в игре.", Theme.Text);
        help.Controls.Add(_noticeLabel);
        _preparationToggle = NewAction("Скрыть инструкцию", Theme.Card, Theme.CardHover, Theme.Text);
        _preparationToggle.MinimumSize = new Size(0, 34);
        _preparationToggle.Padding = new Padding(8, 4, 8, 4);
        _preparation = FlowText(
            "Как подготовить игру:\n"
            + "1. Откройте игру. В настройках игры выберите язык «Українська» — вместо него появится русский. "
            + "Дождитесь, пока язык загрузится.\n"
            + "2. Полностью закройте игру и окно запуска игры (лаунчер). "
            + "Если значок лаунчера остался рядом с часами Windows, закройте и его.\n"
            + "3. Нажмите большую жёлтую кнопку внизу этого окна.", Theme.Text);
        _preparationToggle.Click += (_, _) => SetPreparationVisible(!_preparation.Visible);
        help.Controls.Add(_preparation);
        help.Controls.Add(_preparationToggle);
        helpCard.Controls.Add(help);
        root.Controls.Add(helpCard);
        root.Controls.Add(CreateAutoUpdateCard(out _autoUpdateBox));

        // The action/progress area never scrolls away, even on a small or high-DPI screen.
        var footer = VerticalLayout();
        footer.Name = "PinnedActions";
        footer.BackColor = Theme.Card;
        footer.Padding = new Padding(18, 10, 18, 10);
        shell.Controls.Add(footer, 0, 1);
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true, Margin = new Padding(0)
        };
        _checkButton = NewAction("Проверить снова", Theme.Blue, Theme.Blue, Color.White);
        _applyButton = NewAction("Установить русский язык", Theme.Gold, Theme.GoldHover, Theme.Background);
        _restoreButton = NewAction("Вернуть как было", Color.FromArgb(36, 52, 78), Theme.CardHover, Theme.Text);
        _applyButton.Enabled = _restoreButton.Enabled = false;
        actions.Controls.AddRange(new Control[] { _checkButton, _applyButton, _restoreButton });
        footer.Controls.Add(actions);
        // A TableLayoutPanel measures its AutoSize row at the footer's minimum width, where the three
        // buttons wrap onto separate lines; the row then keeps an empty band under the actions. Size the
        // row from the controls' real heights instead, which also follows wrapping on narrow windows.
        footer.Layout += (_, _) =>
        {
            int height = footer.Padding.Vertical;
            foreach (Control control in footer.Controls)
            {
                if (control.Visible) height += control.Height + control.Margin.Vertical;
            }

            RowStyle row = shell.RowStyles[1];
            if (row.SizeType != SizeType.Absolute || Math.Abs(row.Height - height) > 0.5f)
            {
                shell.RowStyles[1] = new RowStyle(SizeType.Absolute, height);
            }
        };
        _busyLabel = FlowText(_idleStatus, Theme.Text, bold: true);
        _busyLabel.Name = "OperationStatus";
        footer.Controls.Add(_busyLabel);
        _operationProgress = new ProgressBar
        {
            Name = "OperationProgress", Dock = DockStyle.Top, Height = 12,
            Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30,
            Minimum = 0, Maximum = 100, Visible = false, Margin = new Padding(0, 0, 0, 6)
        };
        footer.Controls.Add(_operationProgress);
        _operationHint = FlowText("", Theme.Muted);
        _operationHint.Visible = false;
        footer.Controls.Add(_operationHint);
        _busyTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _busyTimer.Tick += (_, _) => UpdateBusyDisplay();

        var detailsLayout = VerticalLayout();
        var detailsActions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        var toggle = NewAction("Подробности", Theme.Background, Theme.CardHover, Theme.Text);
        var copy = NewAction("Скопировать для поддержки", Theme.Card, Theme.CardHover, Theme.Text);
        detailsActions.Controls.AddRange(new Control[] { toggle, copy });
        detailsLayout.Controls.Add(detailsActions);
        _log = new RichTextBox
        {
            Dock = DockStyle.Top, Height = 240, Visible = false, ReadOnly = true,
            BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(12, 21, 35),
            ForeColor = Theme.Text, Font = new Font("Consolas", 9f),
            DetectUrls = false, WordWrap = true, ScrollBars = RichTextBoxScrollBars.Vertical,
            Margin = new Padding(0, 10, 0, 0)
        };
        toggle.Click += (_, _) =>
        {
            _log.Visible = !_log.Visible;
            toggle.Text = _log.Visible ? "Скрыть подробности" : "Подробности";
        };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_log.TextLength == 0 ? "Проверка ещё не выполнена." : _log.Text);
                copy.Text = "Скопировано";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(this, "Не получилось скопировать текст. Нажмите кнопку ещё раз.",
                    "Поддержка", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        detailsLayout.Controls.Add(_log);
        root.Controls.Add(detailsLayout);

        _pathLabel.Text = _gameRoot;
        _browseButton.Click += async (_, _) =>
        {
            _userFlows++;
            try { await FindOrChooseCacheRootAsync(); }
            finally { _userFlows--; }
        };
        _checkButton.Click += async (_, _) =>
        {
            if (!await CheckPatcherUpdateAsync(showCurrent: false))
                await CheckAsync(showFailureDialog: true);
        };
        _updatePatcherButton.Click += async (_, _) =>
        {
            // A current EXE does not imply current translation data. Continue with the
            // data-only refresh, without starting the self-update check again.
            if (!await CheckPatcherUpdateAsync(showCurrent: true))
                await CheckAsync(showFailureDialog: false);
        };
        _applyButton.Click += async (_, _) => await ApplyOrRecoverAsync();
        _restoreButton.Click += async (_, _) => await RestoreAsync();
        Shown += async (_, _) =>
        {
            StartStaleDownloadCleanup();
            await InitialCheckAsync();
        };
        FormClosing += OnFormClosing;
        InitializeAutoUpdate(startInTray);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitWorkingArea(preferredSize: true);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        FitWorkingArea(preferredSize: false);
    }

    private void FitWorkingArea(bool preferredSize)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int inset = Math.Min(12, Math.Min(area.Width, area.Height) / 40);
        area.Inflate(-inset, -inset);
        int Scale(int value) => (int)Math.Round(value * DeviceDpi / 96d);
        Size chrome = Size - ClientSize;
        MinimumSize = new Size(Math.Min(Scale(560) + chrome.Width, area.Width),
            Math.Min(Scale(460) + chrome.Height, area.Height));
        Size requested = preferredSize ? new Size(Scale(920) + chrome.Width, Scale(780) + chrome.Height) : Size;
        Size = new Size(Math.Min(requested.Width, area.Width), Math.Min(requested.Height, area.Height));
        if (preferredSize)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        }
        else
        {
            Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width),
                Math.Clamp(Top, area.Top, area.Bottom - Height));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _busyTimer?.Dispose();
            _autoTimer?.Dispose();
            _tray?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static TableLayoutPanel VerticalLayout() => new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddRows,
        Margin = new Padding(0), ColumnStyles = { new ColumnStyle(SizeType.Percent, 100f) }
    };

    private static CardPanel NewCard() => new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(14), Margin = new Padding(0, 0, 0, 10)
    };

    private static Label FlowText(string text, Color color, bool bold = false)
    {
        var label = new Label
        {
            Text = text, AutoSize = true, Dock = DockStyle.Top, ForeColor = color,
            UseMnemonic = false, AutoEllipsis = false, Margin = new Padding(0, 0, 0, 8),
            MaximumSize = new Size(760, 0), TextAlign = ContentAlignment.TopLeft,
            Font = new Font("Segoe UI", bold ? 9f : 10f, bold ? FontStyle.Bold : FontStyle.Regular)
        };
        label.ParentChanged += (_, _) =>
        {
            if (label.Parent is not Control parent) return;
            void ResizeLabel() => label.MaximumSize = new Size(
                Math.Max(1, parent.ClientSize.Width - parent.Padding.Horizontal - label.Margin.Horizontal), 0);
            parent.SizeChanged += (_, _) => ResizeLabel();
            ResizeLabel();
        };
        return label;
    }

    private static ActionButton NewAction(string text, Color normal, Color hover, Color foreground) => new(text, normal, hover, foreground)
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(140, 44), Padding = new Padding(14, 8, 14, 8),
        Margin = new Padding(0, 0, 10, 8)
    };

    private static Control CreateHeader(out Button updateButton)
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 1,
            Margin = new Padding(0, 0, 0, 10)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new LogoBadge { Anchor = AnchorStyles.Top | AnchorStyles.Left }, 0, 0);
        var titles = VerticalLayout();
        var title = FlowText("INVOKERS RU", Theme.Text, bold: true);
        title.Font = new Font("Segoe UI", 20f, FontStyle.Bold);
        titles.Controls.Add(title);
        titles.Controls.Add(FlowText("Русский язык для игры Invokers: Titan Legacy", Theme.Muted));
        header.Controls.Add(titles, 1, 0);
        updateButton = NewAction("Обновить программу", Theme.Card, Theme.CardHover, Theme.Text);
        header.Controls.Add(updateButton, 2, 0);
        return header;
    }

    private static CardPanel CreateGameCard(out Label pathLabel, out Label versionLabel,
        out Label stateLabel, out Label statusBadge, out Button browseButton)
    {
        var card = NewCard();
        var layout = VerticalLayout();
        var heading = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0) };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.Controls.Add(FlowText("ВАША ИГРА", Theme.Gold, bold: true), 0, 0);
        browseButton = NewAction("Найти игру", Color.FromArgb(36, 52, 78), Theme.CardHover, Theme.Text);
        heading.Controls.Add(browseButton, 1, 0);
        layout.Controls.Add(heading);
        statusBadge = FlowText("Проверяем игру…", Theme.Text, bold: true);
        statusBadge.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
        statusBadge.Padding = new Padding(8);
        layout.Controls.Add(statusBadge);
        stateLabel = FlowText("Это может занять несколько секунд.", Theme.Muted);
        layout.Controls.Add(stateLabel);
        versionLabel = FlowText("Версия программы: определяется…", Theme.Muted);
        layout.Controls.Add(versionLabel);
        layout.Controls.Add(FlowText("ГДЕ ЛЕЖАТ ЯЗЫКИ ИГРЫ", Theme.Muted, bold: true));
        pathLabel = FlowText(string.Empty, Theme.Muted);
        pathLabel.Font = new Font("Segoe UI", 9f);
        layout.Controls.Add(pathLabel);
        card.Controls.Add(layout);
        return card;
    }

    private async Task InitialCheckAsync()
    {
        if (await CheckPatcherUpdateAsync(showCurrent: false)) return;
        if (!HasCacheTuple(_gameRoot))
        {
            SetBusy(true, "Ищем игру на компьютере");
            try
            {
                CacheSearchResult quickSearch = await SearchCacheRootsAsync(
                    new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) },
                    TimeSpan.FromSeconds(8));
                if (quickSearch.Paths.Count == 1)
                {
                    SelectCacheRoot(quickSearch.Paths[0]);
                    AppendLog($"Папка локализации найдена автоматически: {_gameRoot}");
                }
            }
            finally
            {
                SetBusy(false, string.Empty);
            }
        }

        await CheckAsync(showFailureDialog: false);
    }

    private async Task FindOrChooseCacheRootAsync()
    {
        if (_busy) return;
        SetBusy(true, "Ищем игру на всех дисках компьютера");
        AppendLog("Ищем точный набор файлов локализации на доступных локальных дисках.");
        CacheSearchResult search;
        try
        {
            search = await SearchCacheRootsAsync(GetFixedDriveRoots(), TimeSpan.FromSeconds(60));
        }
        finally
        {
            SetBusy(false, string.Empty);
        }

        string? selectedRoot = search.Paths.Count switch
        {
            0 => null,
            1 => search.Paths[0],
            _ => ChooseFromFoundRoots(search.Paths)
        };
        if (selectedRoot != null)
        {
            SelectCacheRoot(selectedRoot);
            AppendLog($"Выбрана найденная папка локализации: {selectedRoot}");
            await CheckAsync(showFailureDialog: true);
            return;
        }

        string timeoutNotice = search.TimedOut
            ? "Поиск шёл больше минуты и был остановлен. "
            : string.Empty;
        DialogResult manual = MessageBox.Show(
            this,
            timeoutNotice + "Программа не нашла игру сама. Хотите указать папку игры вручную?",
            "Игра не найдена",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button1);
        if (manual == DialogResult.Yes)
            await ChooseCacheRootManuallyAsync();
    }

    private async Task ChooseCacheRootManuallyAsync()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Выберите папку игры Invokers (внутри неё есть папка i18n с языками игры).",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = Directory.Exists(_gameRoot)
                ? _gameRoot
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        string? selectedRoot = ResolveSelectedCacheRoot(dialog.SelectedPath);
        if (selectedRoot == null)
        {
            MessageBox.Show(
                this,
                "В этой папке нет языков игры. Выберите другую папку.\n\n"
                + "Если игра недавно обновилась: откройте игру, выберите в настройках язык English и дождитесь загрузки, "
                + "потом выберите «Українська» и снова дождитесь. Затем полностью закройте игру и окно запуска (лаунчер).",
                "Игра не найдена",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        SelectCacheRoot(selectedRoot);
        AppendLog($"Выбрана папка локализации: {selectedRoot}");
        await CheckAsync(showFailureDialog: true);
    }

    private void SelectCacheRoot(string selectedRoot)
    {
        _gameRoot = Path.GetFullPath(selectedRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        SaveCacheRoot(_gameRoot);
        _pathLabel.Text = _gameRoot;
        _lastPlan = null;
        UpdateButtons();
    }

    private static async Task<CacheSearchResult> SearchCacheRootsAsync(
        IReadOnlyCollection<string> roots,
        TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        return await Task.Run(() => SearchCacheRoots(roots, cancellation.Token));
    }

    private static CacheSearchResult SearchCacheRoots(
        IReadOnlyCollection<string> roots,
        CancellationToken cancellationToken)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            MaxRecursionDepth = 18
        };
        foreach (string root in roots)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (string stampPath in Directory.EnumerateFiles(root, "*uk_UA.bin.*", options))
                {
                    if (cancellationToken.IsCancellationRequested || found.Count >= 32) break;
                    string stampName = Path.GetFileName(stampPath);
                    if (!string.Equals(stampName, "dl_uk_UA.bin.ver", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(stampName, "uk_UA.bin.src", StringComparison.OrdinalIgnoreCase)) continue;
                    string? candidate = Path.GetDirectoryName(stampPath);
                    if (candidate != null && HasCacheTuple(candidate))
                    {
                        string normalized = Path.GetFullPath(candidate)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (seen.Add(normalized)) found.Add(normalized);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Inaccessible trees are skipped; discovery never weakens the later exact file validation.
            }
        }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return new CacheSearchResult(found, cancellationToken.IsCancellationRequested);
    }

    private static IReadOnlyCollection<string> GetFixedDriveRoots()
    {
        var roots = new List<string>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                    roots.Add(drive.RootDirectory.FullName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A drive that cannot be inspected is not a valid automatic candidate.
            }
        }

        return roots;
    }

    private string? ChooseFromFoundRoots(IReadOnlyList<string> paths)
    {
        using var dialog = new Form
        {
            Text = "Выберите игру",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(720, 330),
            MinimumSize = new Size(620, 280),
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Font,
            ShowInTaskbar = false,
            MinimizeBox = false,
            MaximizeBox = false
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 3,
            Padding = new Padding(16)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48f));
        var title = new Label
        {
            Dock = DockStyle.Fill,
            Text = "Игра найдена в нескольких местах. Выберите ту, в которую вы играете:",
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Text
        };
        layout.Controls.Add(title, 0, 0);
        layout.SetColumnSpan(title, 2);
        var list = new ListBox
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Card,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            HorizontalScrollbar = true
        };
        foreach (string path in paths) list.Items.Add(path);
        list.SelectedIndex = 0;
        layout.Controls.Add(list, 0, 1);
        layout.SetColumnSpan(list, 2);
        var select = new Button { Text = "Выбрать", Dock = DockStyle.Fill, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Отмена", Dock = DockStyle.Fill, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(select, 0, 2);
        layout.Controls.Add(cancel, 1, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = select;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK ? list.SelectedItem as string : null;
    }

    private static string? ResolveSelectedCacheRoot(string selectedPath)
    {
        string selected;
        try
        {
            selected = Path.GetFullPath(selectedPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string[] candidates =
        {
            selected,
            Path.Combine(selected, "i18n"),
            Path.Combine(selected, "Invokers", "i18n"),
            Path.Combine(selected, "Hit_Zone", "Invokers", "i18n")
        };
        foreach (string candidate in candidates)
        {
            if (HasCacheTuple(candidate))
            {
                return Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }

        return null;
    }

    private static bool HasCacheTuple(string candidate)
    {
        return File.Exists(Path.Combine(candidate, "dl_en_US.bin"))
            && File.Exists(Path.Combine(candidate, "dl_uk_UA.bin"))
            && (File.Exists(Path.Combine(candidate, "dl_uk_UA.bin.ver"))
                || File.Exists(Path.Combine(candidate, "uk_UA.bin.src")));
    }

    private sealed record CacheSearchResult(IReadOnlyList<string> Paths, bool TimedOut);

    private static string LoadSavedCacheRoot()
    {
        string defaultRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "Hit_Zone", "Invokers", "i18n");
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SettingsRegistryPath, writable: false);
            string? saved = key?.GetValue(CacheRootSettingName) as string;
            if (!string.IsNullOrWhiteSpace(saved) && saved.Length <= 1024 && Path.IsPathFullyQualified(saved))
                return Path.GetFullPath(saved).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A damaged optional preference must not prevent the patcher from starting.
        }

        return defaultRoot;
    }

    private static void SaveCacheRoot(string cacheRoot)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsRegistryPath, writable: true);
            key.SetValue(CacheRootSettingName, cacheRoot, RegistryValueKind.String);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            // The selection still works for this session when the optional preference cannot be saved.
        }
    }

    // refreshChannel: false only for the background re-check while it waits for the game to close.
    private async Task<bool> CheckAsync(bool showFailureDialog, bool refreshChannel = true)
    {
        if (_busy) return false;
        SetBusy(true, "Ищем свежий перевод");
        ShowCheckingStatus("Проверяем игру и ищем свежий перевод…");
        AppendLog("Проверяем стандартный путь, контрольные суммы, версию и запущенные процессы.");
        try
        {
            CliCommandResult? update = null;
            _lastRefreshSucceeded = false;
            if (refreshChannel)
            {
                AppendLog("Проверяем подписанный канал переводов GitHub. При недоступной сети используется последний проверенный пакет.");
                update = await _cli.RunAsync("update-refresh", new[] { "--json" });
                AppendLog(update.CombinedOutput.Length == 0
                    ? $"Проверка обновлений завершилась с кодом {update.ExitCode} без вывода."
                    : update.CombinedOutput);
            }
            SetBusyStage("Проверяем игру");
            CliCommandResult command = await _cli.RunAsync(
                "cache-plan",
                new[] { "--json", "--cache-root", _gameRoot });
            CliPlanResult plan = CliPlanResult.Parse(command);
            string? refreshWarning = update == null ? null : CliPlanResult.ExtractUpdateRefreshWarning(update);
            _lastRefreshSucceeded = update != null && update.ExitCode == 0 && refreshWarning == null;
            if (plan.UpdateProblem == null && !plan.UpdateProblemBlocksApply && refreshWarning != null)
                plan.UpdateProblem = refreshWarning;
            _lastPlan = plan;
            RenderPlan(plan);
            AppendLog(plan.RawOutput.Length == 0 ? $"CLI завершился с кодом {plan.ExitCode} без вывода." : plan.RawOutput);
            return plan.CanApply || plan.CanRestore || plan.CanRecover;
        }
        catch (Exception exception) when (IsExpectedOperationException(exception))
        {
            _lastPlan = null;
            RenderFailure(exception.Message);
            AppendLog("ОШИБКА: " + exception.Message);
            if (showFailureDialog)
            {
                MessageBox.Show(this, "Не получилось проверить игру. Нажмите «Проверить снова». "
                    + "Если ошибка повторяется, нажмите «Скопировать для поддержки» и отправьте текст автору.",
                    "Проверка не удалась", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            return false;
        }
        finally
        {
            SetBusy(false, string.Empty);
        }
    }

    private async Task RestoreAsync()
    {
        _userFlows++; // The background update waits while the player's dialogs are open.
        try
        {
            await RestoreFlowAsync();
        }
        finally
        {
            _userFlows--;
        }
    }

    private async Task RestoreFlowAsync()
    {
        bool actionable = await CheckAsync(showFailureDialog: true);
        CliPlanResult? plan = _lastPlan;
        if (!actionable || plan?.CanRestore != true)
        {
            MessageBox.Show(
                this,
                "Сейчас вернуть как было не получится. Прочитайте подсказку в окне программы. "
                + "Если игра открыта, закройте игру и окно запуска (лаунчер), потом нажмите «Проверить снова».",
                "Не получилось",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        DialogResult confirmation = MessageBox.Show(
            this,
            "Программа уберёт русский язык и вернёт игре её прежние языковые файлы. "
            + "Игра и окно запуска (лаунчер) должны быть закрыты. Продолжить?",
            "Вернуть как было",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes) return;

        await RunMutationAsync(
            "cache-restore",
            new[] { "--acknowledge-risk", RiskAcknowledgement, "--cache-root", _gameRoot },
            "Готово! Игра вернулась к прежнему виду, русский язык убран.");
    }

    private async Task ApplyOrRecoverAsync()
    {
        _userFlows++; // The background update waits while the player's dialogs are open.
        try
        {
            await ApplyOrRecoverFlowAsync();
        }
        finally
        {
            _userFlows--;
        }
    }

    private async Task ApplyOrRecoverFlowAsync()
    {
        bool actionable = await CheckAsync(showFailureDialog: true);
        CliPlanResult? plan = _lastPlan;
        if (!actionable || plan == null)
        {
            MessageBox.Show(
                this,
                "Сейчас установить не получится. Закройте игру и окно запуска (лаунчер), потом нажмите «Проверить снова».",
                "Не получилось",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        if (plan.CanRecover)
        {
            DialogResult recovery = MessageBox.Show(
                this,
                "В прошлый раз установка не закончилась. Программа проверит файлы и попробует всё исправить. Продолжить?",
                "Исправить установку",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (recovery == DialogResult.Yes)
            {
                await RunMutationAsync(
                    "cache-recover",
                    new[] { "--acknowledge-risk", RiskAcknowledgement, "--cache-root", _gameRoot },
                    "Готово! Прерванная установка исправлена. Посмотрите подсказку в окне программы.");
            }
            return;
        }

        if (!plan.CanApply)
        {
            MessageBox.Show(
                this,
                "Сейчас установить русский язык нельзя. Прочитайте подсказку в окне программы — там написано, что сделать.",
                "Установка невозможна",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        bool compatibleRevision = string.Equals(plan.Profile.Mode, "compatible-revision", StringComparison.Ordinal);
        bool metadataOnly = string.Equals(plan.TranslationUpdateKind, "metadata-only", StringComparison.Ordinal);
        int sourceRows = plan.Profile.AppliedTranslations + plan.Profile.EnglishFallbacks;
        string coverage = $"{plan.Profile.AppliedTranslations:N0} из {sourceRows:N0} строк";
        string selectionSummary = metadataOnly
            ? "Тексты перевода уже свежие. Программа только обновит сведения о переводе, в игре ничего не изменится."
            : compatibleRevision
            ? "Игра обновила часть текстов. Русский появится там, где перевод подходит, остальное пока останется на английском.\n\n"
                + $"На русском: {coverage}. На английском: {plan.Profile.EnglishFallbacks:N0}."
            : "Вместо украинского языка в игре появится русский.\n\n"
                + $"На русском: {coverage}.\n"
                + $"Пока на английском: {plan.Profile.EnglishFallbacks:N0}.";
        if (plan.Status == "PatchSupersededByOfficialUpdate")
            selectionSummary += "\n\nПрограмма сама сделает новую резервную копию нынешних файлов игры. Ничего удалять не нужно.";
        DialogResult confirmation = MessageBox.Show(
            this,
            "Проверьте: в настройках игры выбран язык «Українська», а игра и окно запуска (лаунчер) закрыты.\n\n"
            + selectionSummary + "\n\n"
            + "Программа сохранит копию оригинала — всё можно вернуть кнопкой «Вернуть как было».\n"
            + "Это неофициальное изменение игры, поэтому гарантии, что за него не заблокируют аккаунт, нет.\n\n"
            + "Продолжить?",
            metadataOnly
                ? "Обновить сведения о переводе"
                : string.Equals(plan.Status, "PatchSupersededByOfficialUpdate", StringComparison.Ordinal)
                    ? "Обновить русский язык после обновления игры"
                    : plan.TranslationUpdateAvailable
                        || string.Equals(plan.Status, "PatchSupersededByCatalogUpdate", StringComparison.Ordinal)
                        ? "Обновить русский язык"
                        : "Установить русский язык",
            MessageBoxButtons.YesNo,
            compatibleRevision ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);
        if (confirmation != DialogResult.Yes) return;

        if (await RunMutationAsync(
            "cache-apply",
            new[] { "--acknowledge-risk", RiskAcknowledgement, "--cache-root", _gameRoot },
            InstalledDoneText))
            OfferAutoUpdateOnce();
    }

    // interactive: false is the background update from the tray; it reports through the tray icon only.
    private async Task<bool> RunMutationAsync(string command, string[] arguments, string successMessage, bool interactive = true)
    {
        _mutationBusy = true;
        SetBusy(true, command switch
        {
            "cache-restore" => "Возвращаем игру как было",
            "cache-recover" => "Исправляем прерванную установку",
            _ => "Устанавливаем русский язык"
        });
        AppendLog($"Запускаем транзакцию: {command}.");
        try
        {
            CliCommandResult result = await _cli.RunAsync(command, arguments);
            AppendLog(result.CombinedOutput);
            if (result.ExitCode != 0)
            {
                string detail = result.CombinedOutput.Length == 0 ? $"Код завершения: {result.ExitCode}" : result.CombinedOutput;
                if (interactive)
                    MessageBox.Show(this, FriendlyMutationError(detail), "Не получилось", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }

            if (interactive)
                MessageBox.Show(this, successMessage, "Готово", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        catch (Exception exception) when (IsExpectedOperationException(exception))
        {
            AppendLog("ОШИБКА: " + exception.Message);
            if (interactive)
                MessageBox.Show(this, "Что-то пошло не так. " + SupportHint,
                    "Не получилось", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            _mutationBusy = false;
            SetBusy(false, string.Empty);
            await CheckAsync(showFailureDialog: false);
        }
    }

    private void RenderPlan(CliPlanResult plan)
    {
        _pathLabel.Text = string.IsNullOrWhiteSpace(plan.CacheRoot) ? _gameRoot : plan.CacheRoot;
        // Language-file identities (content family, release revisions) stay in the support log only.
        _versionLabel.Text = $"Версия программы: {plan.PatcherVersion}";
        void Show(string title, string summary, string next, Color color, bool steps)
        {
            SetBadge(title, color);
            _stateLabel.Text = summary;
            _stateLabel.ForeColor = color;
            _noticeLabel.Text = next;
            _noticeLabel.ForeColor = Theme.Text;
            SetPreparationVisible(steps);
        }
        string coverage = FriendlyCoverage(plan);
        string restoreHint = plan.CanRestore ? " Чтобы вернуть игру как было, нажмите «Вернуть как было»." : string.Empty;

        if (plan.ProtectionCheck.BlocksApply && plan.Status != "MissingFiles")
            Show("Установка приостановлена", plan.ProtectionCheck.Status == "blocked"
                    ? "В игре найдена защита от изменения файлов, поэтому программа ничего не меняет."
                    : "Программа не смогла проверить защиту игры, поэтому ничего не меняет.",
                "Ничего не удаляйте и не отключайте. " + SupportHint + restoreHint, Theme.Danger, steps: false);
        else if (plan.HasMixedLanguageVersions && !plan.CanApply && !plan.CanRecover && plan.Status != "RecoveryRequired")
            Show("Нужно один раз открыть игру на английском", MixedLanguageSummary, MixedLanguageSteps, Theme.Warning, steps: false);
        else if (plan.LocalProblem == "runtime-cache-input")
            Show("Не получается прочитать языки игры", plan.Message,
                RunningProcessNotice(plan.ProcessConflicts)
                + CloseGameHint + " " + SupportIfStuck,
                Theme.Warning, steps: true);
        else if (plan.CompatibilityFailure != null && !plan.IsPatched && plan.Status != "RecoveryRequired")
            RenderCompatibilityFailure(plan, Show);
        else if (plan.LocalProblem == "signed-profile-unavailable")
            Show("Подходящий перевод пока недоступен",
                "Игра обновилась, а русский перевод для этой версии ещё не готов.",
                "Ничего делать не нужно. Загляните позже и нажмите «Проверить снова» — программа сама скачает перевод, когда он выйдет."
                + restoreHint, Theme.Warning, steps: false);
        else if (plan.Status == "MissingFiles")
            Show("Языки игры не найдены", "Программа не нашла на компьютере скачанные языки игры.",
                "Откройте игру и выберите в настройках язык English, дождитесь загрузки, потом выберите «Українська» и снова дождитесь. "
                + "Затем закройте игру и окно запуска (лаунчер) и нажмите «Проверить снова».", Theme.Warning, steps: true);
        else if (plan.PlanAction == "REFUSE_NONSTANDARD_CACHE_ROOT")
            Show("Эта папка не подходит для установки",
                "Программа может посмотреть эту папку, но не будет изменять файлы в ней.",
                "Нажмите «Найти игру» и выберите обычную папку игры. Если вы уверены, что папка правильная, нажмите «Скопировать для поддержки» и отправьте текст автору.",
                Theme.Warning, steps: false);
        else if (plan.Status == "InconsistentState"
            && plan.Diagnostic.Kind == "local-state" && plan.Diagnostic.Component == "patch-state")
            Show("Нужно проверить прошлую установку", "Программа не может подтвердить, как русский язык был установлен в прошлый раз.",
                "Ничего не удаляйте. " + SupportHint, Theme.Warning, steps: false);
        else if (plan.Status == "InconsistentState")
            Show("Файлы игры изменились", "После установки русского языка игра изменила свои файлы. " + FriendlyRevisionDifference(plan),
                "Нажмите «Проверить снова». " + SupportIfStuck, Theme.Danger, steps: false);
        else if (plan.IsPatched && !plan.TranslationUpdateAvailable)
        {
            string next = plan.ProcessConflicts.Length > 0
                ? "Русский язык уже установлен. Чтобы обновить его или вернуть как было, сначала закройте игру и окно запуска (лаунчер)."
                : InstalledDoneText;
            if (plan.UpdateProblemBlocksApply)
                next += "\n\nНовое обновление перевода пока не скачалось, но установленный русский язык на месте. "
                    + "Загляните позже.";
            else if (plan.UpdateProblem == null)
                next += "\n\nУ вас самая свежая версия перевода.";
            Show("Русский язык установлен",
                $"Всё проверено, русский язык на месте. {coverage}",
                next, Theme.Green, steps: false);
        }
        else if (plan.IsVersionRisk)
            Show("Нужно обновление перевода", FriendlyRevisionDifference(plan),
                "Нажмите «Проверить снова» — программа скачает свежий перевод, если он уже вышел. Если нет, загляните позже.",
                Theme.Warning, steps: false);
        else if (plan.UpdateProblemBlocksApply)
            Show("Перевод пока не скачался", "Программа не смогла получить перевод из интернета.",
                "Проверьте, что интернет работает, и нажмите «Проверить снова». Если не помогло, нажмите «Обновить программу» вверху.",
                Theme.Warning, steps: false);
        else if (plan.ProcessConflicts.Length > 0 || plan.PlanAction == "REFUSE_CLOSE_GAME_AND_LAUNCHER")
            Show("Игра ещё открыта", "Пока открыта игра или окно запуска игры (лаунчер), установить русский язык нельзя.",
                RunningProcessNotice(plan.ProcessConflicts)
                + "Закройте игру и окно запуска (лаунчер), в том числе значок рядом с часами Windows, потом нажмите «Проверить снова».",
                Theme.Warning, steps: true);
        else if (plan.CanRecover || plan.Status == "RecoveryRequired")
            Show("Установка была прервана", "В прошлый раз установка не закончилась (например, выключился компьютер).",
                plan.CanRecover ? "Нажмите «Исправить установку» и не запускайте игру, пока программа не закончит."
                    : "Ничего не удаляйте. " + SupportHint, Theme.Warning, steps: false);
        else if (plan.CanApply)
        {
            bool updating = plan.TranslationUpdateAvailable || plan.Status is "PatchSupersededByOfficialUpdate" or "PatchSupersededByCatalogUpdate";
            bool partial = plan.Profile.Mode == "compatible-revision" && plan.Profile.EnglishFallbacks > 0;
            string englishNote = plan.Profile.EnglishFallbacks > 0 ? " Часть строк пока останется на английском." : string.Empty;
            Show(updating ? "Можно обновить русский язык" : partial ? "Можно установить русский язык (частично)" : "Всё готово к установке", coverage,
                plan.TranslationUpdateKind == "metadata-only"
                    ? "Тексты перевода уже свежие. Нажмите «Обновить русский язык», чтобы программа сохранила новые сведения о переводе."
                    : plan.Status == "PatchSupersededByOfficialUpdate"
                    ? "Игра обновилась и вернула свой язык. Нажмите «Обновить русский язык» — программа сама сделает новую резервную копию, ничего удалять не нужно."
                        + englishNote
                    : $"Нажмите «{(updating ? "Обновить русский язык" : "Установить русский язык")}». Программа сохранит копию оригинала, и всё можно будет вернуть как было."
                        + englishNote,
                Theme.Green, steps: true);
        }
        else if (plan.PlanAction == "REFUSE_DEV_WRITES_DISABLED")
            Show("Это тестовая версия программы", "Она только проверяет игру и не устанавливает русский язык.",
                "Скачайте обычный установщик программы со страницы загрузки автора.", Theme.Warning, steps: false);
        else
            Show("Пока нельзя установить", "Программа пока не может установить русский язык.",
                "Нажмите «Проверить снова». " + SupportIfStuck, Theme.Warning, steps: true);

        if (plan.UpdateProblem != null && !plan.UpdateProblemBlocksApply)
            _noticeLabel.Text += "\n\nНе удалось проверить свежий перевод через интернет, поэтому используется уже скачанный.";
        _noticeLabel.Text += PatcherVersionNotice(plan);
        UpdateButtons();
    }

    private void SetPreparationVisible(bool visible)
    {
        _preparation.Visible = visible;
        _preparationToggle.Text = visible ? "Скрыть инструкцию" : "Как подготовить игру?";
    }

    private static string FriendlyCoverage(CliPlanResult plan)
    {
        int applied = plan.IsPatched && !plan.TranslationUpdateAvailable
            ? plan.State?.AppliedTranslations ?? plan.Profile.AppliedTranslations
            : plan.Profile.AppliedTranslations;
        int untranslated = plan.Profile.EnglishFallbacks;
        int meaningful = applied + Math.Max(0, untranslated);
        string result = meaningful > 0
            ? $"Переведено строк: {applied:N0} из {meaningful:N0}."
            : $"Переведено строк: {applied:N0}.";
        if (untranslated > 0)
            result += $" Пока на английском: {untranslated:N0}.";
        return result;
    }

    private static void RenderCompatibilityFailure(CliPlanResult plan, Action<string, string, string, Color, bool> show)
    {
        CompatibilityFailureInfo failure = plan.CompatibilityFailure!;
        switch (failure.Code)
        {
            case "runtime-state-unreadable":
            case "runtime-backup-unavailable":
            case "runtime-state-untrusted":
            case "journal-authentication":
                show("Нужно проверить прошлую установку",
                    failure.Code == "runtime-backup-unavailable"
                        ? "Программа не может прочитать резервную копию от прошлой установки русского языка."
                        : "Программа не может подтвердить, как русский язык был установлен в прошлый раз.",
                    "Ничего не удаляйте и не переустанавливайте игру. " + SupportHint, Theme.Warning, false);
                break;
            case "catalog-no-current-matches":
                show("Для этих текстов нужен свежий перевод",
                    $"Игра обновила тексты, а перевод для них ещё не готов. Строк без перевода: {failure.EnglishFallbacks ?? 0:N0}.",
                    "Ничего делать не нужно. Загляните позже и нажмите «Проверить снова» — программа сама скачает перевод, когда он выйдет.",
                    Theme.Warning, false);
                break;
            case "signed-profile-unavailable":
                show("Подходящий перевод пока недоступен", "Игра обновилась, а русский перевод для этой версии ещё не готов.",
                    "Ничего делать не нужно. Загляните позже и нажмите «Проверить снова» — программа сама скачает перевод, когда он выйдет.",
                    Theme.Warning, false);
                break;
            default:
                show("Не получается проверить языки игры",
                    failure.Code == "runtime-container-unsupported" ? "Эта версия игры пока не поддерживается."
                        : failure.Code is "runtime-input-access-denied" or "runtime-input-unavailable"
                            ? "Программе не удалось открыть языковые файлы игры."
                            : "Языковые файлы игры выглядят не так, как ожидалось.",
                    CloseGameHint + " " + SupportIfStuck, Theme.Warning, true);
                break;
        }
    }

    private static string RunningProcessNotice(string[] conflicts)
    {
        if (conflicts.Length == 0) return string.Empty;
        // CLI entries are "name (pid; image path)". Keep full paths in the support log only.
        string Compact(string item)
        {
            int separator = item.IndexOf(';');
            string text = separator >= 0 ? item[..separator] + ")" : item;
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            return text.Length <= 100 ? text : text[..97] + "…";
        }
        string list = string.Join(", ", conflicts.Take(4).Select(Compact));
        if (conflicts.Length > 4) list += $" и ещё {conflicts.Length - 4}";
        return "Сейчас открыто: " + list + ". ";
    }

    private static string FriendlyRevisionDifference(CliPlanResult plan)
    {
        return plan.Diagnostic.Component switch
        {
            "english-source" => "Игра обновила английские тексты.",
            "ukrainian-base" => "Игра обновила украинские тексты.",
            "catalog-sha256" => "Файл перевода не скачался или повреждён.",
            "version-stamp" => "Игра обновила свои языковые файлы.",
            _ => "Языковые файлы игры отличаются от ожидаемых."
        };
    }

    private void RenderFailure(string message)
    {
        SetBadge("Проверка не удалась", Theme.Danger);
        _versionLabel.Text = "Версия программы: не определена";
        _stateLabel.Text = "Не получилось проверить игру.";
        _stateLabel.ForeColor = Theme.Danger;
        _noticeLabel.Text = "Нажмите «Проверить снова». " + SupportIfStuck;
        _noticeLabel.ForeColor = Theme.Danger;
        SetPreparationVisible(true);
        UpdateButtons();
    }

    private void SetBadge(string text, Color color)
    {
        _idleStatus = text;
        if (!_busy) UpdateBusyDisplay();
        _statusBadge.Text = text;
        _statusBadge.BackColor = Color.FromArgb(
            Math.Max(0, color.R - 80),
            Math.Max(0, color.G - 80),
            Math.Max(0, color.B - 80));
        _statusBadge.ForeColor = color;
    }

    private void SetBusy(bool busy, string label)
    {
        if (busy && !_busy) _operationClock.Restart();
        _busy = busy;
        _busyStage = label;
        _downloadPercent = null;
        _operationProgress.Visible = busy;
        _operationHint.Visible = busy;
        _operationProgress.Style = ProgressBarStyle.Marquee;
        _operationProgress.MarqueeAnimationSpeed = busy ? 30 : 0;
        if (busy) _busyTimer.Start();
        else
        {
            _busyTimer.Stop();
            _operationClock.Stop();
        }
        UpdateBusyDisplay();
        UseWaitCursor = busy;
        UpdateButtons();
    }

    private void ShowCheckingStatus(string summary)
    {
        // Clear the previous verdict before a modal self-update dialog appears.
        // Otherwise a stale "files missing" banner appears to describe the new check.
        SetBadge("Идёт проверка", Theme.Muted);
        _stateLabel.Text = summary;
        _stateLabel.ForeColor = Theme.Muted;
        _noticeLabel.Text = "Подождите немного. Пока программа только смотрит, в игре ничего не меняется.";
        _noticeLabel.ForeColor = Theme.Text;
    }

    private void SetBusyStage(string stage)
    {
        _busyStage = stage;
        _downloadPercent = null;
        _operationProgress.Style = ProgressBarStyle.Marquee;
        _operationProgress.MarqueeAnimationSpeed = 30;
        UpdateBusyDisplay();
    }

    private void ShowDownloadProgress(int percent)
    {
        if (!_busy) return;
        if (percent >= 100)
        {
            SetBusyStage("Скачано. Проверяем файл");
            return;
        }
        _busyStage = "Скачиваем новую версию программы";
        _downloadPercent = Math.Clamp(percent, 0, 100);
        _operationProgress.Style = ProgressBarStyle.Continuous;
        _operationProgress.Value = _downloadPercent.Value;
        UpdateBusyDisplay();
    }

    private void UpdateBusyDisplay()
    {
        if (!_busy)
        {
            _busyLabel.Text = _idleStatus;
            return;
        }
        TimeSpan elapsed = _operationClock.Elapsed;
        string time = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        string progress = _downloadPercent.HasValue ? $" · {_downloadPercent}%" : string.Empty;
        _busyLabel.Text = $"{_busyStage}{progress} · {time}";
        _operationHint.Text = _mutationBusy
            ? "Не закрывайте эту программу и не запускайте игру, пока она не закончит."
            : "Подождите немного, результат появится сам.";
    }

    private void UpdateButtons()
    {
        _checkButton.Enabled = !_busy;
        _browseButton.Enabled = !_busy;
        _updatePatcherButton.Enabled = !_busy;
        _applyButton.Text = _lastPlan?.CanRecover == true
            ? "Исправить установку"
            : string.Equals(_lastPlan?.TranslationUpdateKind, "metadata-only", StringComparison.Ordinal)
                ? "Обновить русский язык"
            : _lastPlan?.TranslationUpdateAvailable == true
                || string.Equals(_lastPlan?.Status, "PatchSupersededByOfficialUpdate", StringComparison.Ordinal)
                || string.Equals(_lastPlan?.Status, "PatchSupersededByCatalogUpdate", StringComparison.Ordinal)
                ? "Обновить русский язык"
                : _lastPlan?.IsPatched == true
                    ? "Русский язык установлен"
                : "Установить русский язык";
        _applyButton.Enabled = !_busy && (_lastPlan?.CanApply == true || _lastPlan?.CanRecover == true);
        _restoreButton.Enabled = !_busy && _lastPlan?.CanRestore == true;
    }

    private void AppendLog(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            string trimmed = text.Trim();
            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                text = System.Text.Json.Nodes.JsonNode.Parse(trimmed)?.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }) ?? text;
        }
        catch (System.Text.Json.JsonException) { }
        if (_log.TextLength > 180000) _log.Text = _log.Text[^90000..];
        string timestamp = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
        if (_log.TextLength > 0) _log.AppendText(Environment.NewLine + Environment.NewLine);
        _log.AppendText($"[{timestamp}] {text.Trim()}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private static string PatcherVersionNotice(CliPlanResult plan)
    {
        return plan.ChannelAuthority?.PatcherDisposition switch
        {
            "UpdateAvailable" => $"\n\nВышла новая версия программы ({plan.ChannelAuthority.LatestPatcherVersion}). Нынешняя тоже работает, но лучше нажать «Обновить программу» вверху.",
            "TooOld" when plan.CanRestore || plan.CanRecover => $"\n\nДля нового перевода нужна новая версия программы ({plan.ChannelAuthority.MinimumPatcherVersion}): нажмите «Обновить программу» вверху. Вернуть как было можно и сейчас.",
            "TooOld" => $"\n\nДля нового перевода нужна новая версия программы ({plan.ChannelAuthority.MinimumPatcherVersion}): нажмите «Обновить программу» вверху.",
            _ => string.Empty
        };
    }

    private static string NonBlockingRefreshNotice(CliPlanResult plan)
    {
        if (plan.UpdateProblem == null || plan.UpdateProblemBlocksApply) return string.Empty;
        return plan.Catalog.ExactMatch
            ? " Свежесть данных GitHub сейчас не удалось подтвердить; используется уже проверенный локальный или встроенный каталог."
            : " Свежесть данных GitHub сейчас не удалось подтвердить.";
    }

    private static string CatalogSourceNotice(CliPlanResult plan)
    {
        if (!plan.Catalog.ExactMatch) return string.Empty;
        return plan.Catalog.Source switch
        {
            "Remote" => " Выбранный каталог: актуальный пакет GitHub.",
            "CachedCurrent" => " Выбранный каталог: ранее проверенный локальный кэш GitHub.",
            "LastKnownGood" => " Выбранный каталог: предыдущая проверенная копия.",
            "embedded" => " Выбранный каталог: встроенная проверенная копия.",
            _ => string.Empty
        };
    }

    private static string DiagnosticComponentName(string component)
    {
        return component switch
        {
            "english-source" => "английский источник (EN)",
            "ukrainian-base" => "украинская база (UK)",
            "version-stamp" => "маркер версии кэша",
            "catalog-sha256" => "каталог перевода",
            "source-hint-coverage" => "совпадение EN-исходников и UK-подсказок",
            "loc1-schema" => "схема LOC1",
            "content-guid" => "семейство контента GUID",
            "locale-slot" => "locale slot EN/UK",
            "ordered-keyset" => "порядок ключей LOC1",
            "missing-files" => "фиксированный набор EN/UK/stamp",
            "signed-profile-unavailable" => "профиль перевода для текущих языковых файлов",
            "official-base-refresh" => "официальный UK-файл после обновления",
            "journal" => "журнал незавершённой операции",
            "journal-authentication" => "проверка журнала незавершённой операции",
            "patch-state" => "записанное состояние патчера",
            _ => component
        };
    }

    private static string DiagnosticComparison(CliPlanResult plan)
    {
        if (plan.Diagnostic.Current == null && plan.Diagnostic.Expected == null) return string.Empty;
        return plan.Diagnostic.Component switch
        {
            "english-source" => $"EN сейчас {FormatCorpus(plan.Observed.EnglishContent, plan.Observed.EnglishReleaseRevision, plan.Observed.EnglishLocaleRevision)}; "
                + $"перевод подготовлен для {FormatCorpus(plan.Profile.EnglishContent, plan.Profile.EnglishReleaseRevision, plan.Profile.EnglishLocaleRevision)}.",
            "ukrainian-base" => $"UK сейчас {FormatCorpus(plan.Observed.BaseContent, plan.Observed.BaseReleaseRevision, plan.Observed.BaseLocaleRevision)}; "
                + $"перевод подготовлен для {FormatCorpus(plan.Profile.BaseContent, plan.Profile.BaseReleaseRevision, plan.Profile.BaseLocaleRevision)}.",
            "version-stamp" => $"Маркер игры сейчас {plan.Observed.GameVersion ?? "не читается"}; профиль перевода ожидает {plan.Profile.GameVersion}.",
            "catalog-sha256" => $"Выбранный каталог: {FormatCatalogSource(plan.Catalog.Source)}, отпечаток {ShortDigest(plan.Catalog.Sha256)}; "
                + $"профиль перевода ожидает {ShortDigest(plan.Profile.CatalogSha256)}.",
            "source-hint-coverage" => CoverageComparison(plan),
            "loc1-schema" => $"Схема LOC1 сейчас EN {plan.Observed.EnglishSchema?.ToString() ?? "не читается"}, UK {plan.Observed.BaseSchema?.ToString() ?? "не читается"}; поддерживается схема {plan.Profile.Loc1Schema}.",
            "content-guid" => $"Семейство контента сейчас EN {ShortGuid(plan.Observed.EnglishContentGuid)}, UK {ShortGuid(plan.Observed.BaseContentGuid)}; ожидается {ShortGuid(plan.Profile.ContentGuid)}.",
            "locale-slot" => $"Locale slot сейчас EN {plan.Observed.EnglishLocaleId?.ToString() ?? "?"}, UK {plan.Observed.BaseLocaleId?.ToString() ?? "?"}; ожидается EN {plan.Profile.EnglishLocaleId}, UK {plan.Profile.BaseLocaleId}.",
            "ordered-keyset" => $"Порядок ключей LOC1 сейчас {ShortDigest(plan.Observed.OrderedKeysetSha256)}; ожидается {ShortDigest(plan.Profile.OrderedKeysetSha256)}.",
            "missing-files" => "Не удалось прочитать полный фиксированный набор EN/UK/stamp по пути установки игры.",
            "signed-profile-unavailable" => $"Языковые файлы найдены: EN {FormatCorpus(plan.Observed.EnglishContent, plan.Observed.EnglishReleaseRevision, plan.Observed.EnglishLocaleRevision)}, "
                + $"UK {FormatCorpus(plan.Observed.BaseContent, plan.Observed.BaseReleaseRevision, plan.Observed.BaseLocaleRevision)}. Подписанного профиля для них пока нет.",
            "official-base-refresh" => $"Официальный UK-файл сейчас {FormatCorpus(plan.Observed.BaseContent, plan.Observed.BaseReleaseRevision, plan.Observed.BaseLocaleRevision)}; "
                + "состояние установленного перевода относится к предыдущему официальному UK-файлу.",
            "journal" => "Журнал незавершённой операции не прошёл аутентификацию состояния.",
            "journal-authentication" => "Найден журнал незавершённой операции, но его нельзя однозначно связать с проверенным профилем, резервной копией и текущими файлами.",
            "patch-state" => "Записанное состояние патчера не совпадает с текущими файлами и проверенным профилем.",
            _ => $"Компонент: {DiagnosticComponentName(plan.Diagnostic.Component)}; текущее и ожидаемое значения не совпали."
        };
    }

    private static string FormatCorpus(string? content, uint? releaseRevision, uint? localeRevision)
    {
        if (content == null) return "не читается";
        string release = releaseRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";
        string revision = localeRevision.HasValue ? localeRevision.Value.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) : "????????";
        return $"{content} (release {release}, revision {revision})";
    }

    private static string CoverageComparison(CliPlanResult plan)
    {
        int sourceRows = checked(plan.Profile.AppliedTranslations + plan.Profile.EnglishFallbacks);
        if (plan.Profile.AppliedTranslations == 0)
            return $"Ни одна из {sourceRows:N0} переводимых строк не прошла одновременную проверку EN-исходника и UK-подсказки; нужен свежий каталог перевода.";
        return $"Все проверки прошли {plan.Profile.AppliedTranslations:N0} из {sourceRows:N0} переводимых строк; {plan.Profile.EnglishFallbacks:N0} останутся на английском до обновления каталога.";
    }

    private static string FormatCatalogSource(string? source) => source switch
    {
        "Remote" => "GitHub",
        "CachedCurrent" => "локальный кэш GitHub",
        "LastKnownGood" => "предыдущая проверенная копия",
        "embedded" => "встроенная копия",
        "ChannelHead" => "метаданные канала GitHub",
        _ => "не найден"
    };

    private static string ShortDigest(string? digest)
    {
        return string.IsNullOrWhiteSpace(digest) ? "не читается" : digest[..Math.Min(12, digest.Length)];
    }

    private static string ShortGuid(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "не читается" : value[..Math.Min(8, value.Length)];
    }

    private async Task<bool> CheckPatcherUpdateAsync(bool showCurrent)
    {
        if (_busy) return false;
        SetBusy(true, "Проверяем, нет ли новой версии программы");
        ShowCheckingStatus("Проверяем, нет ли новой версии программы, потом проверим игру…");
        bool started = false;
        try
        {
            using var client = new PatcherUpdateClient();
            VerifiedPatcherUpdate update = await client.CheckAsync();
            Version installed = typeof(MainForm).Assembly.GetName().Version ?? new Version(0, 0, 0);
            if (update.Version <= installed)
            {
                AppendLog($"Обновление приложения: установлена актуальная версия {installed.Major}.{installed.Minor}.{installed.Build}.");
                if (showCurrent) MessageBox.Show(this, "У вас самая свежая версия программы.", "Обновление программы",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            AppendLog($"Доступен патчер {update.Version}. Подпись манифеста проверена.");
            if (MessageBox.Show(this,
                $"Вышла новая версия программы: {update.Version}.\n\n{update.Notes}\n\n"
                + "Скачать и установить её сейчас? Программа закроется и сама откроется снова. "
                + "Русский язык в игре не изменится. Windows может показать предупреждение о неизвестном издателе.",
                "Обновление программы", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return false;
            AppendLog("Скачиваем установщик по подписанному описанию обновления. Проверяем размер, SHA-256 и версию EXE.");
            SetBusyStage("Готовимся скачать новую версию");
            _pendingInstaller = await client.DownloadAsync(update, installed,
                new Progress<int>(ShowDownloadProgress));
            SetBusyStage("Запускаем установку новой версии");
            Process? setup = Process.Start(PatcherUpdateClient.CreateInstallerStartInfo(_pendingInstaller));
            if (setup == null) throw new InvalidOperationException("Windows не запустила установщик.");
            setup.Dispose();
            started = true;
            // Older downloaded installers are no longer needed; the one just launched stays (it is also locked).
            PatcherUpdateClient.DeleteStaleDownloads(keepInstallerPath: _pendingInstaller.Path);
        }
        catch (Exception exception) when (IsExpectedOperationException(exception)
            || exception is System.Net.Http.HttpRequestException or OperationCanceledException
            or System.Security.Cryptography.CryptographicException)
        {
            _pendingInstaller?.Dispose();
            _pendingInstaller = null;
            AppendLog("Автообновление приложения недоступно: " + exception.Message);
            if (showCurrent) MessageBox.Show(this, "Не получилось обновить программу. Проверьте, что интернет работает, и попробуйте ещё раз. "
                + SupportIfStuck,
                "Обновление программы", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { SetBusy(false, string.Empty); }
        if (started)
        {
            _exitRequested = true; // A self-update must really exit, not hide in the notification area.
            Close(); // Release the running mutex by exiting normally, never kill other applications.
        }
        return started;
    }

    private void StartStaleDownloadCleanup()
    {
        // Leftover self-update installers from earlier sessions. Setup that just updated this patcher may still be
        // running from its download folder; that file is locked and too young, so it is retried once later.
        _ = Task.Run(async () =>
        {
            try
            {
                (int _, int remaining) = PatcherUpdateClient.DeleteStaleDownloads(
                    keepInstallerPath: Volatile.Read(ref _pendingInstaller)?.Path);
                if (remaining == 0) return;
                await Task.Delay(PatcherUpdateClient.StaleDownloadRetryDelay).ConfigureAwait(false);
                PatcherUpdateClient.DeleteStaleDownloads(keepInstallerPath: Volatile.Read(ref _pendingInstaller)?.Path);
            }
            catch (Exception exception) when (IsExpectedOperationException(exception))
            {
                // Disk cleanup is best effort and must never disturb the patcher.
            }
        });
    }

    private void OpenVerifiedPatcherPage()
    {
        string? url = _lastPlan?.ChannelAuthority?.DownloadPage;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            AppendLog("Не удалось открыть страницу Releases: " + exception.Message);
        }
    }

    private static string DisplayStatus(string status)
    {
        return status switch
        {
            "UnknownBuild" => "наблюдаемые файлы не прошли проверку совместимости",
            "MissingFiles" => "файлы игры не найдены по стандартному пути",
            "InconsistentState" => "файлы изменены после предыдущей операции",
            "RecoveryRequired" => "предыдущая транзакция требует восстановления",
            "CompatibleOriginal" => "оригинальные файлы найдены, но запись не разрешена",
            "PatchSupersededByOfficialUpdate" => "игра обновилась и вернула оригинальную локализацию",
            "PatchSupersededByCatalogUpdate" => "для установленной русификации доступен более свежий перевод",
            "PatchedByThisTool" => "русская локализация установлена",
            _ => string.IsNullOrWhiteSpace(status) ? "не удалось распознать ответ патчера" : status
        };
    }

    private static string FriendlyMutationError(string detail)
    {
        if (detail.Contains("Another patcher process is already working", StringComparison.OrdinalIgnoreCase))
            return "Программа уже открыта в другом окне и сейчас занята. Дождитесь, пока она закончит, и нажмите «Проверить снова».";
        if (detail.Contains("Patcher lock file is held", StringComparison.OrdinalIgnoreCase))
            return "Программа уже открыта в другом окне и сейчас занята. Дождитесь, пока она закончит, и нажмите «Проверить снова».";
        if (detail.Contains("Close the game and launcher", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("running game/launcher", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Close game/launcher processes", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Close these game/launcher processes", StringComparison.OrdinalIgnoreCase))
            return "Игра ещё открыта. Закройте игру и окно запуска (лаунчер), в том числе значок рядом с часами Windows, потом нажмите «Проверить снова».";
        if (detail.Contains("Translation catalog", StringComparison.OrdinalIgnoreCase))
            return "Файл перевода не скачался или повреждён. Проверьте, что интернет работает, и нажмите «Проверить снова» — программа скачает его заново.";
        if (detail.Contains("exact compatible original tuple", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("pinned", StringComparison.OrdinalIgnoreCase))
            return "Пока программа работала, файлы игры изменились. Нажмите «Проверить снова».";
        // The full CLI output is already in the support log; the dialog stays short.
        return "Что-то пошло не так. " + SupportHint;
    }

    private static bool IsExpectedOperationException(Exception exception)
    {
        return exception is IOException
            || exception is InvalidDataException
            || exception is InvalidOperationException
            || exception is UnauthorizedAccessException
            || exception is Win32Exception;
    }


    private void OnFormClosing(object? sender, FormClosingEventArgs eventArgs)
    {
        if (HideToTrayInsteadOfClosing(eventArgs)) return;
        if (!_busy) return;
        eventArgs.Cancel = true;
        MessageBox.Show(
            this,
            "Подождите, программа ещё работает. Окно можно будет закрыть, когда она закончит.",
            "Подождите",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
