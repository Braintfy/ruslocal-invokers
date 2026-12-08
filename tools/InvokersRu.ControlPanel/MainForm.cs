using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using InvokersRu.Gui;

namespace InvokersRu.ControlPanel;

/// <summary>
/// Owner control panel: one window for translation releases, patcher releases and repository status.
/// Every action runs an existing repository script; the panel adds status, confirmations and a log.
/// </summary>
internal sealed class MainForm : Form
{
    private const string TranslationScript = @"scripts\translation-update\Update-Translation.ps1";
    private const string PatcherScript = @"scripts\release-patcher\Release-Patcher.ps1";
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private readonly string _repository;
    private readonly string _logDirectory;
    private readonly List<ActionButton> _actions = new();

    private readonly Label _translationPublished = Line();
    private readonly Label _translationExpiry = Line();
    private readonly Label _translationGame = Line();
    private readonly Label _translationPending = Line();
    private readonly Label _engineState = Line();
    private readonly ComboBox _engine = Combo();
    private readonly ComboBox _engineModel = Combo();
    private ActionButton _deepseekKey = null!;

    // Engine ids match Update-Translation.ps1 -Engine.
    private static readonly (string Id, string Title)[] Engines =
    {
        ("codex", "Codex — подписка ChatGPT"),
        ("opencode", "OpenCode — бесплатные модели"),
        ("deepseek", "DeepSeek — свой ключ API"),
    };
    private readonly Label _patcherVersions = Line();
    private readonly Label _patcherBuild = Line();
    private readonly Label _projectGit = Line();
    private readonly Label _projectDisk = Line();
    private readonly RichTextBox _log = new();
    private readonly Label _runState = Line();
    private readonly ActionButton _stop;

    private ActionButton _prepare = null!, _publishTranslation = null!, _translationNotes = null!, _renew = null!;
    private ActionButton _buildPatcher = null!, _patcherNotes = null!, _publishPatcher = null!, _refresh = null!;

    private JsonElement? _translation;
    private JsonElement? _patcher;
    private Process? _running;
    private StreamWriter? _logFile;
    private bool _stoppable;

    public MainForm(string repository)
    {
        _repository = repository;
        _logDirectory = Path.Combine(repository, "work", "control-panel-logs");
        Text = "InvokersRu — пульт";
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.None; // sizes below are scaled explicitly with Px(): WinForms auto-scaling skipped the nested tables
        ClientSize = Sz(1400, 940);
        Load += (_, _) => FitWorkingArea();
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (ArgumentException) { }

        _stop = new ActionButton("Остановить", Theme.Danger, Color.FromArgb(245, 120, 128), Color.White) { Width = Px(150), Height = Px(46), Enabled = false };
        _stop.Click += (_, _) => StopRunning();

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = Pad(20), BackColor = Theme.Background };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildCards(), 0, 1);
        root.Controls.Add(BuildLog(), 0, 2);
        Controls.Add(root);

        Shown += async (_, _) =>
        {
            PruneOldLogs();
            AppendLog("Здесь будет видно, что делает запущенная команда. Копия каждого запуска сохраняется в work\\control-panel-logs (14 дней).", Theme.Muted);
            await RefreshStatusAsync();
        };
        FormClosing += OnFormClosing;
    }

    // ------------------------------------------------------------------ layout

    private void FitWorkingArea()
    {
        // Same approach as the patcher window: scale from 96 DPI and never exceed the screen's working area.
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int Scale(int value) => (int)Math.Round(value * DeviceDpi / 96d);
        Size chrome = Size - ClientSize;
        MinimumSize = new Size(Math.Min(Scale(1300) + chrome.Width, area.Width), Math.Min(Scale(760) + chrome.Height, area.Height));
        Size = new Size(Math.Min(Size.Width, area.Width), Math.Min(Size.Height, area.Height));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }

    private Control BuildHeader()
    {
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = Pad(0, 0, 0, 14) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new LogoBadge { Margin = Pad(0, 0, 14, 0) }, 0, 0);
        var titles = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = Pad(0, 4, 0, 0) };
        titles.Controls.Add(new Label { Text = "Пульт InvokersRu", AutoSize = true, ForeColor = Theme.Text, Font = new Font("Segoe UI Semibold", 18f, FontStyle.Bold) });
        titles.Controls.Add(new Label { Text = "Перевод, выпуск патчера и состояние проекта в одном окне", AutoSize = true, ForeColor = Theme.Muted });
        header.Controls.Add(titles, 1, 0);
        _refresh = Button("Обновить статус", secondary: true, width: Px(180));
        _refresh.Click += async (_, _) => await RefreshStatusAsync();
        _refresh.Anchor = AnchorStyles.Right;
        header.Controls.Add(_refresh, 2, 0);
        return header;
    }

    private Control BuildCards()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = Pad(0, 0, 0, 14) };
        for (int i = 0; i < 3; i++) row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _prepare = Button("Подготовить");
        _prepare.Click += (_, _) => PrepareTranslation();
        _translationNotes = Button("Текст для игроков", secondary: true);
        _translationNotes.Click += (_, _) => OpenNotes(PendingNotesFile());
        _publishTranslation = Button("Опубликовать");
        _publishTranslation.Click += (_, _) => RunTranslation("Publish",
            "Перевод получат все игроки, когда нажмут «Проверить» в патчере.\n\nОпубликовать?");
        _renew = Button("Продлить подпись", secondary: true);
        _renew.Click += (_, _) => RunTranslation("Renew",
            "Текущий перевод будет переподписан ещё на 40 дней. Сам перевод не меняется.\n\nПродлить?");
        row.Controls.Add(Card("Перевод",
            new Control[] { _translationPublished, _translationExpiry, _translationGame, _translationPending, BuildEnginePicker(), _engineState },
            new[] { _prepare, _translationNotes, _publishTranslation, _renew },
            "Порядок: подготовить, проверить текст для игроков, опубликовать."));

        _buildPatcher = Button("Собрать");
        _buildPatcher.Click += (_, _) => RunScript(PatcherScript, new[] { "-Action", "Build" }, "Сборка установщика", stoppable: true,
            "Соберу установщик из текущего кода (5–10 минут). Ничего не публикуется.\n\nСобрать?");
        _patcherNotes = Button("Текст для игроков", secondary: true);
        _patcherNotes.Click += (_, _) => OpenNotes(PatcherNotesFile(createIfMissing: true));
        _publishPatcher = Button("Опубликовать");
        _publishPatcher.Click += (_, _) => RunScript(PatcherScript, new[] { "-Action", "Publish" }, "Публикация патчера", stoppable: false,
            $"Все игроки с патчером 3.1.5 и новее получат предложение обновиться до {Field(_patcher, "source_version")}, " +
            "ссылки на скачивание начнут отдавать новый установщик.\n\nОпубликовать?");
        row.Controls.Add(Card("Патчер",
            new Control[] { _patcherVersions, _patcherBuild },
            new[] { _buildPatcher, _patcherNotes, _publishPatcher },
            "Порядок: собрать, написать текст для игроков, опубликовать. Новую версию в коде готовит агент."));

        ActionButton folder = Button("Папка проекта", secondary: true);
        folder.Click += (_, _) => Open(_repository);
        ActionButton releases = Button("Страница выпусков", secondary: true);
        releases.Click += (_, _) => Open("https://github.com/Braintfy/ruslocal-invokers/releases");
        ActionButton logs = Button("Журналы", secondary: true);
        logs.Click += (_, _) => { Directory.CreateDirectory(_logDirectory); Open(_logDirectory); };
        row.Controls.Add(Card("Проект и диск",
            new Control[] { _projectGit, _projectDisk },
            new[] { folder, releases, logs },
            null));
        return row;
    }

    private Control BuildLog()
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Margin = Pad(0) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = Theme.Card };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "Журнал", AutoSize = true, ForeColor = Theme.Text, Font = new Font("Segoe UI Semibold", 13f, FontStyle.Bold), Margin = Pad(0, 0, 0, 6) }, 0, 0);
        layout.Controls.Add(_stop, 1, 0);
        _runState.Text = "Ничего не запущено.";
        layout.Controls.Add(_runState, 0, 1);
        layout.SetColumnSpan(_runState, 2);
        _log.Dock = DockStyle.Fill;
        _log.ReadOnly = true;
        _log.BorderStyle = BorderStyle.None;
        _log.BackColor = Color.FromArgb(11, 19, 33);
        _log.ForeColor = Theme.Text;
        _log.Font = new Font("Consolas", 9.5f);
        _log.Margin = Pad(0, 10, 0, 0);
        _log.WordWrap = true;
        layout.Controls.Add(_log, 0, 2);
        layout.SetColumnSpan(_log, 2);
        card.Controls.Add(layout);
        return card;
    }

    private Control Card(string title, Control[] lines, ActionButton[] buttons, string? hint)
    {
        // Nested auto-sized FlowLayoutPanels wrap every child onto its own line, so fixed-width tables are used here.
        var card = new CardPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Pad(0, 0, 14, 0), Padding = Pad(20, 16, 20, 16) };
        var stack = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Px(20), Px(16)), BackColor = Theme.Card, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ContentWidth + Px(10)));
        stack.Controls.Add(new Label { Text = title, AutoSize = true, ForeColor = Theme.Gold, Font = new Font("Segoe UI Semibold", 13f, FontStyle.Bold), Margin = Pad(0, 0, 0, 6) });
        foreach (Control line in lines) { line.MaximumSize = Sz(400, 0); line.Margin = Pad(0, 2, 0, 2); stack.Controls.Add(line); }
        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Pad(0, 10, 0, 0), BackColor = Theme.Card, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, (ContentWidth + Px(10)) / 2));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, (ContentWidth + Px(10)) / 2));
        foreach (ActionButton button in buttons) grid.Controls.Add(button);
        stack.Controls.Add(grid);
        if (hint != null)
        {
            stack.Controls.Add(new Label { Text = hint, AutoSize = true, MaximumSize = new Size(ContentWidth, 0), ForeColor = Theme.Muted, Font = new Font("Segoe UI", 9f), Margin = Pad(0, 6, 0, 0) });
        }
        card.Controls.Add(stack);
        return card;
    }

    private int ContentWidth => Px(400);

    private int Px(int value) => (int)Math.Round(value * DeviceDpi / 96d);
    private Size Sz(int width, int height) => new(Px(width), Px(height));
    private Padding Pad(int all) => new(Px(all));
    private Padding Pad(int left, int top, int right, int bottom) => new(Px(left), Px(top), Px(right), Px(bottom));

    private static Label Line() => new() { AutoSize = true, ForeColor = Theme.Text };

    private ActionButton Button(string text, bool secondary = false, int? width = null)
    {
        ActionButton button = secondary
            ? new ActionButton(text, Theme.CardHover, Theme.Border, Theme.Text)
            : new ActionButton(text, Theme.Gold, Theme.GoldHover, Color.FromArgb(20, 22, 28));
        button.Width = width ?? (ContentWidth - Px(10)) / 2;
        button.Height = Px(42);
        button.Margin = Pad(0, 0, 10, 10);
        _actions.Add(button);
        return button;
    }

    // ------------------------------------------------------------------ status

    private async Task RefreshStatusAsync()
    {
        if (_running != null) return;
        SetBusy(true, "Обновляю статус…");
        _translationPublished.Text = "Проверяю опубликованный перевод…";
        _translationExpiry.Text = _translationGame.Text = _translationPending.Text = "";
        _patcherVersions.Text = "Проверяю патчер…";
        _patcherBuild.Text = "";

        Task<JsonElement?> translation = ReadJsonStatusAsync(TranslationScript);
        Task<JsonElement?> patcher = ReadJsonStatusAsync(PatcherScript);
        Task projectStatus = RefreshProjectAsync();
        _translation = await translation;
        _patcher = await patcher;
        await projectStatus;
        ShowTranslation();
        ShowPatcher();
        SetBusy(false, "Статус обновлён " + DateTime.Now.ToString("HH:mm", Russian) + ".");
    }

    private async Task<JsonElement?> ReadJsonStatusAsync(string script)
    {
        try
        {
            var (exitCode, output, error) = await ScriptRunner.CaptureAsync(ScriptRunner.PowerShell(_repository, script, new[] { "-Action", "Status", "-Json" }));
            string? json = output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith('{'));
            if (exitCode == 0 && json != null) return JsonDocument.Parse(json).RootElement.Clone();
            AppendLog($"Не удалось получить статус ({Path.GetFileName(script)}): {FirstLine(error + output)}", Theme.Danger);
        }
        catch (Exception exception) when (exception is IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            AppendLog($"Не удалось получить статус ({Path.GetFileName(script)}): {exception.Message}", Theme.Danger);
        }
        return null;
    }

    private void ShowTranslation()
    {
        if (_translation is not JsonElement status)
        {
            _translationPublished.Text = "Статус перевода недоступен (подробности в журнале).";
            _translationPublished.ForeColor = Theme.Danger;
            return;
        }
        _translationPublished.ForeColor = Theme.Text;
        _translationPublished.Text = $"У игроков: выпуск {Field(status, "sequence")}, строк {Number(status, "record_count")}.";
        if (DateTime.TryParse(Field(status, "expires_utc"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime expires))
        {
            int days = (int)Math.Floor((expires - DateTime.UtcNow).TotalDays);
            _translationExpiry.Text = days < 0
                ? $"Подпись истекла {-days} дн. назад: новые игроки не могут установить перевод. Нажмите «Продлить подпись»."
                : $"Подпись действует ещё {days} дн. (до {expires.ToLocalTime().ToString("d MMMM yyyy", Russian)}).";
            _translationExpiry.ForeColor = days < 0 ? Theme.Danger : days < 10 ? Theme.Warning : Theme.Green;
        }
        JsonElement game = status.GetProperty("game");
        _translationGame.Text = $"Игра на этом ПК: английский {Short(Field(game, "dl_en_US.bin"))}, украинский {Short(Field(game, "dl_uk_UA.bin"))}.";
        if (status.GetProperty("pending_run").ValueKind == JsonValueKind.Object)
        {
            JsonElement pending = status.GetProperty("pending_run");
            _translationPending.Text = $"Готов к публикации: перевод для {Short(Field(pending, "english_version"))} " +
                $"(новых строк {Number(pending, "translated_ids")}, на вычитку {Number(pending, "flagged_for_review")}, без перевода {Number(pending, "failed_jobs")}).";
            _translationPending.ForeColor = Theme.Gold;
        }
        else
        {
            _translationPending.Text = "Неопубликованных переводов нет.";
            _translationPending.ForeColor = Theme.Muted;
        }
        ShowEngines();
        UpdateButtons();
    }

    private void ShowPatcher()
    {
        if (_patcher is not JsonElement status)
        {
            _patcherVersions.Text = "Статус патчера недоступен (подробности в журнале).";
            _patcherVersions.ForeColor = Theme.Danger;
            return;
        }
        _patcherVersions.ForeColor = Theme.Text;
        _patcherVersions.Text = $"У игроков: {Field(status, "published_version")}. В коде: {Field(status, "source_version")}.";
        bool newer = status.GetProperty("newer_in_source").GetBoolean();
        bool built = status.GetProperty("installer").ValueKind == JsonValueKind.String;
        bool notes = status.GetProperty("notes_present").GetBoolean();
        if (!newer)
        {
            _patcherBuild.Text = "Новой версии в коде нет: выпускать нечего.";
            _patcherBuild.ForeColor = Theme.Muted;
        }
        else
        {
            _patcherBuild.Text = (built ? "Установщик собран." : "Установщик ещё не собран.") + (notes ? " Текст для игроков готов." : " Текст для игроков не написан.");
            _patcherBuild.ForeColor = built && notes ? Theme.Gold : Theme.Text;
        }
        UpdateButtons();
    }

    private async Task RefreshProjectAsync()
    {
        try
        {
            var (_, porcelain, _) = await ScriptRunner.CaptureAsync(ScriptRunner.Git(_repository, "status", "--porcelain"));
            var (_, ahead, _) = await ScriptRunner.CaptureAsync(ScriptRunner.Git(_repository, "rev-list", "--count", "origin/main..HEAD"));
            int changed = porcelain.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
            int.TryParse(ahead.Trim(), out int unpushed);
            _projectGit.Text = changed == 0 && unpushed == 0
                ? "Код: всё сохранено и отправлено на GitHub."
                : $"Код: изменённых файлов {changed}, неотправленных коммитов {unpushed}. Попросите агента закоммитить и запушить.";
            _projectGit.ForeColor = changed == 0 && unpushed == 0 ? Theme.Green : Theme.Warning;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _projectGit.Text = "Git не найден.";
        }
        var drive = new DriveInfo(Path.GetPathRoot(_repository)!);
        double freeGb = drive.AvailableFreeSpace / 1024d / 1024 / 1024;
        double workGb = await Task.Run(() => DirectorySize(Path.Combine(_repository, "work"))) / 1024d / 1024 / 1024;
        _projectDisk.Text = $"Свободно на диске {drive.Name.TrimEnd('\\')} {freeGb:0} ГБ. Рабочая папка work занимает {workGb:0.0} ГБ.";
        _projectDisk.ForeColor = freeGb < 50 ? Theme.Danger : Theme.Text;
    }

    private void UpdateButtons()
    {
        bool idle = _running == null;
        foreach (ActionButton button in _actions) button.Enabled = idle;
        if (!idle) return;
        bool pending = _translation is JsonElement t && t.GetProperty("pending_run").ValueKind == JsonValueKind.Object;
        _publishTranslation.Enabled = pending;
        _prepare.Enabled = EngineReady();
        _translationNotes.Enabled = pending;
        bool newer = _patcher is JsonElement p && p.GetProperty("newer_in_source").GetBoolean();
        bool built = _patcher is JsonElement q && q.GetProperty("installer").ValueKind == JsonValueKind.String;
        bool notes = _patcher is JsonElement r && r.GetProperty("notes_present").GetBoolean();
        _buildPatcher.Enabled = newer && !built;
        _patcherNotes.Enabled = newer;
        _publishPatcher.Enabled = newer && built && notes;
    }

    // ------------------------------------------------------------------ actions

    private Control BuildEnginePicker()
    {
        var panel = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Theme.Card, Margin = Pad(0, 10, 0, 0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(260)));
        panel.Controls.Add(new Label { Text = "Чем переводить:", AutoSize = true, ForeColor = Theme.Muted, Anchor = AnchorStyles.Left, Margin = Pad(0, 0, 8, 6) }, 0, 0);
        foreach (var engine in Engines) _engine.Items.Add(engine.Title);
        _engine.SelectedIndex = 0;
        _engine.Width = Px(260);
        _engine.SelectedIndexChanged += (_, _) => ShowEngines();
        panel.Controls.Add(_engine, 1, 0);
        panel.Controls.Add(new Label { Text = "Модель:", AutoSize = true, ForeColor = Theme.Muted, Anchor = AnchorStyles.Left, Margin = Pad(0, 0, 8, 6) }, 0, 1);
        _engineModel.Width = Px(260);
        panel.Controls.Add(_engineModel, 1, 1);
        _deepseekKey = Button("Ключ DeepSeek", secondary: true, width: Px(260));
        _deepseekKey.Height = Px(34);
        _deepseekKey.Margin = Pad(0, 2, 0, 0);
        _deepseekKey.Click += (_, _) => EditDeepSeekKey();
        panel.Controls.Add(_deepseekKey, 1, 2);
        return panel;
    }

    private static ComboBox Combo() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
        BackColor = Theme.CardHover, ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, 6),
    };

    private string SelectedEngine => Engines[Math.Max(0, _engine.SelectedIndex)].Id;

    private void ShowEngines()
    {
        string engine = SelectedEngine;
        JsonElement? state = _translation is JsonElement t && t.TryGetProperty("engines", out JsonElement engines)
            && engines.TryGetProperty(engine, out JsonElement value) ? value : null;
        bool ready = state is JsonElement s && s.GetProperty("ready").GetBoolean();
        _engineState.Text = state == null ? "Состояние движка неизвестно." : (ready ? "Готов: " : "Не готов: ") + Field(state, "detail") + ".";
        _engineState.ForeColor = state == null ? Theme.Muted : ready ? Theme.Green : Theme.Warning;

        _engineModel.Items.Clear();
        if (engine == "codex") _engineModel.Items.Add("как в настройках Codex");
        else if (engine == "deepseek") { _engineModel.Items.Add("deepseek-chat"); _engineModel.Items.Add("deepseek-reasoner"); }
        else if (state is JsonElement o && o.TryGetProperty("models", out JsonElement models) && models.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement model in models.EnumerateArray()) _engineModel.Items.Add(model.GetString()!);
        }
        if (_engineModel.Items.Count == 0) _engineModel.Items.Add("по умолчанию");
        _engineModel.SelectedIndex = 0;
        _engineModel.Enabled = engine != "codex" && _engineModel.Items.Count > 1;
        _deepseekKey.Visible = engine == "deepseek";
        _prepare.Enabled = _running == null && ready;
    }

    private bool EngineReady() =>
        _translation is JsonElement t && t.TryGetProperty("engines", out JsonElement engines)
        && engines.TryGetProperty(SelectedEngine, out JsonElement state) && state.GetProperty("ready").GetBoolean();

    private void PrepareTranslation()
    {
        string engine = SelectedEngine;
        var arguments = new List<string> { "-Action", "Prepare", "-Engine", engine };
        // Codex uses its own config; other engines always get the model shown, even when it is the only one.
        string? model = engine != "codex" && _engineModel.SelectedItem is string shown && shown != "по умолчанию" ? shown : null;
        if (model != null) { arguments.Add("-Model"); arguments.Add(model); }
        string note = engine switch
        {
            "opencode" => "Бесплатные модели OpenCode работают, пока не кончится их дневной лимит. Если лимит кончится, запустите подготовку позже или другим движком: готовые части сохранятся.\n\n",
            "deepseek" => "DeepSeek платный: оплата идёт с баланса вашего ключа API (обычно это копейки за обновление).\n\n",
            _ => "",
        };
        RunScript(TranslationScript, arguments.ToArray(), "Подготовка перевода", stoppable: true,
            $"{Engines[_engine.SelectedIndex].Title} переведёт новые строки игры. Это занимает от получаса до нескольких часов, игрокам ничего не отправляется.\n\n" +
            note + "Перед запуском откройте игру на English, затем на «Українська», и полностью закройте игру и лаунчер.\n\nНачать?");
    }

    private void EditDeepSeekKey()
    {
        // Stored only as the Windows user variable DEEPSEEK_API_KEY; never written to the repository or the log.
        using var dialog = new Form
        {
            Text = "Ключ DeepSeek", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, BackColor = Theme.Background, ForeColor = Theme.Text, Font = Font,
            ClientSize = Sz(520, 200), AutoScaleMode = AutoScaleMode.None,
        };
        var hint = new Label { Text = "Ключ API с platform.deepseek.com. Он сохранится в переменной Windows DEEPSEEK_API_KEY этого пользователя, в проект не попадёт. Пустое поле удаляет ключ.", Location = new Point(Px(16), Px(14)), Size = Sz(488, 64), ForeColor = Theme.Muted };
        var box = new TextBox { UseSystemPasswordChar = true, Location = new Point(Px(16), Px(84)), Width = Px(488), BackColor = Theme.CardHover, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle };
        var save = new ActionButton("Сохранить", Theme.Gold, Theme.GoldHover, Color.FromArgb(20, 22, 28)) { Location = new Point(Px(16), Px(130)), Size = Sz(200, 42), DialogResult = DialogResult.OK };
        var cancel = new ActionButton("Отмена", Theme.CardHover, Theme.Border, Theme.Text) { Location = new Point(Px(228), Px(130)), Size = Sz(140, 42), DialogResult = DialogResult.Cancel };
        dialog.Controls.AddRange(new Control[] { hint, box, save, cancel });
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string? key = string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
        Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", key, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", key, EnvironmentVariableTarget.Process);
        AppendLog(key == null ? "Ключ DeepSeek удалён." : "Ключ DeepSeek сохранён.", Theme.Muted);
        _ = RefreshStatusAsync();
    }

    private void RunTranslation(string action, string confirmation)
    {
        string title = action switch { "Prepare" => "Подготовка перевода", "Publish" => "Публикация перевода", _ => "Продление подписи" };
        var arguments = new List<string> { "-Action", action };
        if (action == "Publish")
        {
            // Publish exactly the run the panel shows, not whatever directory happens to sort last.
            if (_translation is not JsonElement t || t.GetProperty("pending_run").ValueKind != JsonValueKind.Object)
            {
                MessageBox.Show(this, "Неопубликованного перевода нет. Обновите статус.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            arguments.Add("-Run");
            arguments.Add(Field(t.GetProperty("pending_run"), "run"));
        }
        RunScript(TranslationScript, arguments.ToArray(), title, stoppable: action == "Prepare", confirmation);
    }

    private void RunScript(string script, string[] arguments, string title, bool stoppable, string confirmation)
    {
        if (_running != null) return;
        if (MessageBox.Show(this, confirmation, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        _log.Clear();
        Directory.CreateDirectory(_logDirectory);
        // Named by script and action only: other arguments (models like "opencode/x-free", run names) are not path-safe.
        int actionIndex = Array.IndexOf(arguments, "-Action");
        string action = actionIndex >= 0 && actionIndex + 1 < arguments.Length ? arguments[actionIndex + 1] : "run";
        string kind = script == PatcherScript ? "patcher" : "translation";
        string logPath = Path.Combine(_logDirectory, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-{kind}-{action}.log");
        _logFile = new StreamWriter(logPath, append: false, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        AppendLog($"{title}: {DateTime.Now.ToString("d MMMM yyyy, HH:mm", Russian)}", Theme.Gold);

        var process = new Process { StartInfo = ScriptRunner.PowerShell(_repository, script, arguments), EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) BeginInvoke(() => AppendLog(e.Data, null)); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) BeginInvoke(() => AppendLog(e.Data, Theme.Danger)); };
        process.Exited += (_, _) => BeginInvoke(async () => await OnFinishedAsync(process, title));
        _running = process;
        _stoppable = stoppable;
        SetBusy(true, $"{title}: выполняется…");
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private async Task OnFinishedAsync(Process process, string title)
    {
        process.WaitForExit();
        int exitCode = process.ExitCode;
        process.Dispose();
        _running = null;
        bool success = exitCode == 0;
        AppendLog(success ? $"{title}: готово." : $"{title}: не получилось (код {exitCode}). Что пошло не так, написано выше красным или в последних строках.",
            success ? Theme.Green : Theme.Danger);
        _logFile?.Dispose();
        _logFile = null;
        SetBusy(false, success ? $"{title}: готово." : $"{title}: ошибка, см. журнал.");
        _runState.ForeColor = success ? Theme.Green : Theme.Danger;
        await RefreshStatusAsync();
        _runState.Text = success ? $"{title}: готово." : $"{title}: ошибка, см. журнал.";
        _runState.ForeColor = success ? Theme.Green : Theme.Danger;
    }

    private void StopRunning()
    {
        if (_running == null || !_stoppable) return;
        if (MessageBox.Show(this, "Остановить? Уже сделанная часть сохранится, при следующем запуске работа продолжится с этого места.",
                "Остановить", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try { _running.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_running == null) return;
        if (!_stoppable)
        {
            MessageBox.Show(this, "Сейчас идёт публикация. Дождитесь окончания, чтобы не оставить выпуск наполовину.", "Пульт", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            e.Cancel = true;
            return;
        }
        if (MessageBox.Show(this, "Работа ещё идёт. Остановить её и закрыть пульт?", "Пульт", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        try { _running.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }

    private void SetBusy(bool busy, string state)
    {
        _runState.Text = state;
        _runState.ForeColor = busy ? Theme.Gold : Theme.Muted;
        if (busy) foreach (ActionButton button in _actions) button.Enabled = false;
        else UpdateButtons();
        _stop.Enabled = busy && _running != null && _stoppable;
        UseWaitCursor = busy && _running == null;
    }

    private string? PendingNotesFile() =>
        _translation is JsonElement t && t.GetProperty("pending_run").ValueKind == JsonValueKind.Object
            ? Field(t.GetProperty("pending_run"), "notes_file")
            : null;

    private string? PatcherNotesFile(bool createIfMissing)
    {
        if (_patcher is not JsonElement p) return null;
        string path = Field(p, "notes_file");
        if (createIfMissing && !File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"Патчер {Field(p, "source_version")}. Новое: \n", new System.Text.UTF8Encoding(false));
        }
        return path;
    }

    private void OpenNotes(string? path)
    {
        if (path == null || !File.Exists(path)) return;
        using Process? editor = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false });
        AppendLog($"Открыт текст для игроков: {path}. Сохраните файл в Блокноте и закройте его.", Theme.Muted);
        _ = RefreshAfterEditAsync(editor);
    }

    private async Task RefreshAfterEditAsync(Process? editor)
    {
        if (editor == null) return;
        await editor.WaitForExitAsync();
        if (_running == null) await RefreshStatusAsync();
    }

    private static void Open(string target)
    {
        using Process? _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ log

    private void AppendLog(string line, Color? color)
    {
        string clean = System.Text.RegularExpressions.Regex.Replace(line, @"\x1B\[[0-9;]*[A-Za-z]", "");
        _logFile?.WriteLine(clean);
        Color resolved = color ?? (clean.StartsWith("== ", StringComparison.Ordinal) ? Theme.Gold
            : clean.Contains("ERROR", StringComparison.Ordinal) || clean.Contains("ошибк", StringComparison.OrdinalIgnoreCase) ? Theme.Danger
            : Theme.Text);
        _log.SelectionStart = _log.TextLength;
        _log.SelectionLength = 0;
        _log.SelectionColor = resolved;
        _log.AppendText(clean + Environment.NewLine);
        _log.ScrollToCaret();
    }

    private void PruneOldLogs()
    {
        // Owner rule: log folders keep at most 14 days.
        if (!Directory.Exists(_logDirectory)) return;
        foreach (string file in Directory.EnumerateFiles(_logDirectory, "*.log"))
        {
            try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-14)) File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string Field(JsonElement? element, string name) =>
        element is JsonElement e && e.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : "?";

    private static string Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetInt64(out long number)
            ? number.ToString("N0", Russian)
            : "?";

    private static string Short(string contentVersion) => contentVersion.StartsWith("Prod_", StringComparison.Ordinal) ? contentVersion[5..] : contentVersion;

    private static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "нет вывода";

    private static long DirectorySize(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (FileInfo file in new DirectoryInfo(path).EnumerateFiles("*", options)) total += file.Length;
        return total;
    }
}
