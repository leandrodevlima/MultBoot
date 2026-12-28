using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GravadorSD.Core;

namespace GravadorSD.App
{
    public sealed class MainForm : Form
    {
        private enum Phase { Init, Missing, Empty, Ready, Countdown, Running, Done }

        /// <summary>
        /// Identidade do cartão no momento em que o operador confirmou (ou em que o modo bancada iniciou):
        /// porta, disco, tamanho, leitor, contador de troca de mídia e SHA-256 do início do cartão.
        /// A gravação só começa se o cartão no slot ainda for esse.
        /// </summary>
        private sealed class CardIdentity
        {
            public DiskInfo Disk;
            public string ReaderId;
            public string HeadSha;
            public int HeadLength;

            public const int HeadBytes = 1024 * 1024;

            /// <summary>Null se o cartão atual ainda confere nos dados que não exigem leitura; senão, o motivo.</summary>
            public string QuickMismatch(string readerId, DiskInfo cur)
            {
                if (cur == null || !cur.MediaPresent) return "o cartão foi removido";
                if (readerId != ReaderId) return "a porta do slot mudou";
                if (cur.Number != Disk.Number) return "o número do disco mudou";
                if (cur.Size != Disk.Size) return "o tamanho do cartão mudou";
                if (cur.Model != Disk.Model || cur.Serial != Disk.Serial) return "o leitor mudou";
                if (Disk.MediaChangeCount >= 0 && cur.MediaChangeCount >= 0 && cur.MediaChangeCount != Disk.MediaChangeCount)
                    return "o cartão foi trocado (contador de troca de mídia do leitor)";
                return null;
            }
        }

        private sealed class Slot
        {
            public int Number;                // número fixo da porta (não muda quando outras portas somem)
            public string Name;
            public string ReaderId;           // porta física (e entrada do leitor) deste slot
            public string ReaderLabel = "";   // último nome conhecido do leitor
            public string ImagePath = "";
            public DiskInfo Current;          // estado atual da porta (null = nada conectado)
            public Phase Phase = Phase.Init;
            public bool Fresh;                // cartão inserido com o programa observando
            public DateTime CountdownEnd;
            public DiskInfo CountdownDisk;    // cartão que iniciou a contagem do modo bancada
            public long JobChangeCount = -1, DoneChangeCount = -1;
            public bool DoneOk;
            public bool LastWasRead;          // o último trabalho foi uma leitura para .img (o cartão não foi alterado)
            public int JobDisk = -1;          // número do disco em uso pelo trabalho em andamento (-1 = nenhum)
            public bool ErrorHold;            // modo bancada: falhou e não volta a gravar sozinho até o operador clicar em Liberar
            public string Stage = "";         // etapa do trabalho em andamento (para dizer onde a falha aconteceu)
            public ErrorInfo LastError;       // causa da última falha (classificada)
            public string LastErrorMessage = "";
            public DateTime LastErrorTime;
            public int UsbEvent;              // número da queda geral do USB a que a falha pertence (0 = nenhuma)
            public string HoldReason = "";
            public CancellationTokenSource Cts;
            public volatile string StatusText = "—";
            public volatile int Percent;
            public volatile int RunState;     // 0 ocioso, 1 trabalhando, 2 ok, 3 erro
            public Card Row;
            public Badge Badge;
            public Picker Reader;
            public Picker Image;
            public SlotStatus View;
            public FlatButton Action;
        }

        private sealed class JobOptions
        {
            public bool Format, Wipe, Write, Verify;
            public string Label;
        }

        private readonly IDiskProvider _provider;
        private readonly bool _sim;
        private readonly List<Slot> _slots = new List<Slot>();
        private FlowLayoutPanel _rowsPanel;
        private Label _emptyRows;
        private Picker _defaultImage;
        private string _defaultImagePath = "";
        private TextField _label;
        private TextBox _log;
        private Toggle _tFormat, _tWipe, _tWrite, _tVerify, _tBench;
        private FlatButton _btnStartAll, _btnCancelAll, _btnLogs, _btnApply, _btnRecover;
        private Label _summary, _benchPill;
        private readonly System.Windows.Forms.Timer _uiTimer = new System.Windows.Forms.Timer();
        private readonly object _logLock = new object();
        private readonly Queue<string> _pendingLog = new Queue<string>();
        private readonly ToolTip _tip = new ToolTip();

        private List<DiskInfo> _readers = new List<DiskInfo>();
        private bool _bench, _suppressBenchEvent, _firstScan = true, _closing;
        private volatile string[] _protPaths = new string[0];
        private readonly AutoResetEvent _pollNow = new AutoResetEvent(false);
        private Thread _poller;
        private int _okToday, _failToday;
        private string _counterDate = "";
        private string _readFolder = "";
        private bool _readSaveSha;            // salvar .sha256 junto da imagem lida (padrão: não)

        private static readonly int[] CountdownChoices = { 3, 5, 10 };
        private int _countdownSeconds = 3;   // tempo da contagem do modo bancada (escolhido ao ativar; fica salvo)
        private const int PollIntervalMs = 700;
        /// <summary>Modo bancada grava sozinho só até 128 GB (cartão de "128 GB" tem ~119 GiB); acima disso, só manual.</summary>
        private const long BenchMaxBytes = 128L << 30;
        // Varredura de contingência (o Windows não informou as portas USB): só vale se persistir por este tempo.
        private const int FallbackScanMs = 5000;
        private DateTime? _fallbackSince;

        private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GravadorSDMulti");
        private static readonly string LogDir = Path.Combine(DataDir, "logs");
        private static readonly string ConfigFile = Path.Combine(DataDir, "config.txt");

        public MainForm(IDiskProvider provider, bool sim)
        {
            _provider = provider;
            _sim = sim;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = Program.AppName + " " + Program.Version + (sim ? "  [SIMULAÇÃO]" : "");
            Theme.ApplyIcon(this);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            ClientSize = new Size(1180, 810);
            MinimumSize = new Size(1040, 760);
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            BuildUi();
            ResumeLayout(true);
            LoadConfig();
            UpdateProtectedPaths();
            foreach (var s in _slots) RefreshSlotView(s);
            UpdateHeader();

            _uiTimer.Interval = 100;
            _uiTimer.Tick += (s, e) => UiTick();
            _uiTimer.Start();
            Shown += (s, e) => StartPoller();
            FormClosing += OnClosing;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.DarkTitleBar(this);
        }

        // ================================================================== Interface
        private void BuildUi()
        {
            // Cabeçalho e configuração compactos para sobrar altura para os slots (5 linhas em telas de notebook).
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(22, 10, 22, 18), BackColor = Theme.Bg };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
            Controls.Add(root);
            root.Controls.Add(BuildHeader(), 0, 0);
            root.Controls.Add(BuildConfig(), 0, 1);
            root.Controls.Add(BuildSlots(), 0, 2);
            root.Controls.Add(BuildActions(), 0, 3);
            root.Controls.Add(BuildLog(), 0, 4);
        }

        private Control BuildHeader()
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0) };
            var icon = new Panel { Size = new Size(38, 38), Location = new Point(0, 4), BackColor = Theme.Bg };
            icon.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Theme.FillRound(g, Theme.Accent, new RectangleF(0, 0, icon.Width - 1, icon.Height - 1), 11 * Theme.Scale(icon));
                if (Theme.GlyphFont != null) Theme.Glyph(g, Glyphs.Sd, 15f, Color.White, icon.ClientRectangle);
                else TextRenderer.DrawText(g, "SD", Theme.F(11f, FontStyle.Bold), icon.ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            var title = new Label { Text = Program.AppName, Font = Theme.F(15.5f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(50, 0), BackColor = Theme.Bg };
            var sub = new Label { Text = "Formatação  ·  gravação de imagem  ·  verificação  —  vários cartões ao mesmo tempo", Font = Theme.F(9f), ForeColor = Theme.Dim, AutoSize = true, Location = new Point(51, 28), BackColor = Theme.Bg };
            _summary = new Label { Text = "", Font = Theme.F(9.5f), ForeColor = Theme.Dim, AutoSize = false, TextAlign = ContentAlignment.MiddleRight, Anchor = AnchorStyles.Top | AnchorStyles.Right, Size = new Size(360, 20), BackColor = Theme.Bg };
            _benchPill = new Label { Text = "MODO BANCADA ATIVO", Font = Theme.F(8.5f, FontStyle.Bold), ForeColor = Theme.Bg, BackColor = Theme.Warning, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, Size = new Size(160, 22), Anchor = AnchorStyles.Top | AnchorStyles.Right, Visible = false };
            p.Controls.AddRange(new Control[] { icon, title, sub, _summary, _benchPill });
            p.Resize += (s, e) =>
            {
                // Medidas já na escala da tela (o Resize acontece depois do ajuste automático de DPI).
                _summary.Location = new Point(p.Width - _summary.Width, p.Height - _summary.Height);
                _benchPill.Location = new Point(p.Width - _benchPill.Width, 0);
            };
            return p;
        }

        private Control BuildConfig()
        {
            var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 6), Padding = new Padding(18, 10, 18, 8) };
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Theme.Surface };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // "Imagem padrão" aparece na segunda linha do próprio campo (economiza uma linha da tela).
            _defaultImage = new Picker { Dock = DockStyle.Fill, Glyph = Glyphs.File, Placeholder = "Imagem padrão: clique para escolher a imagem (.img) ou arraste o arquivo aqui", Margin = new Padding(0, 2, 10, 2) };
            _defaultImage.Click += (s, e) => { var f = PickImage(_defaultImagePath); if (f != null) { SetDefaultImage(f); ApplyDefaultImage(); } };
            EnableDrop(_defaultImage, f => { SetDefaultImage(f); ApplyDefaultImage(); });
            t.Controls.Add(_defaultImage, 0, 0);
            _btnApply = new FlatButton("Aplicar a todos", ButtonKind.Secondary, Glyphs.Apply) { Margin = new Padding(0, 6, 0, 0), Height = 40 };
            _btnApply.Click += (s, e) => ApplyDefaultImage();
            t.Controls.Add(_btnApply, 1, 0);

            var steps = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0, 4, 0, 0) };
            _tFormat = new Toggle("Formatar", true);
            var lbl = new Label { Text = "Rótulo", ForeColor = Theme.Dim, AutoSize = true, Margin = new Padding(0, 8, 8, 0), BackColor = Theme.Surface };
            _label = new TextField(110) { Margin = new Padding(0, 0, 14, 0) };
            _tWipe = new Toggle("Apagar tudo", false) { Margin = new Padding(0, 0, 22, 0) };
            _label.Box.Text = "BOOT";
            _label.Box.MaxLength = 11;
            _tWrite = new Toggle("Gravar imagem", true);
            _tVerify = new Toggle("Verificar após gravar", true);
            _tFormat.CheckedChanged += (s, e) => UpdateEnabled();
            _tWrite.CheckedChanged += (s, e) => UpdateEnabled();
            steps.Controls.AddRange(new Control[] { StepNumber("1"), _tFormat, lbl, _label, _tWipe, StepNumber("2"), _tWrite, StepNumber("3"), _tVerify });
            _tip.SetToolTip(_tWipe, "Formatação completa: antes de formatar, grava zeros no dispositivo inteiro\n(como o \"Overwrite format\" do SD Card Formatter). Nada do conteúdo anterior pode\nser recuperado. Demora o tempo de gravar a capacidade toda.");
            t.Controls.Add(steps, 0, 1);
            t.SetColumnSpan(steps, 2);
            // Tela estreita ou fonte maior: encurta os textos das chaves em vez de cortar a última.
            steps.Resize += (s, e) => FitSteps(steps);
            steps.HandleCreated += (s, e) => FitSteps(steps);
            card.Controls.Add(t);
            return card;
        }

        private Control StepNumber(string n)
        {
            var c = new Label { Text = n, AutoSize = false, Size = new Size(22, 22), Margin = new Padding(0, 5, 8, 0), TextAlign = ContentAlignment.MiddleCenter, Font = Theme.F(8.5f, FontStyle.Bold), ForeColor = Theme.Accent, BackColor = Theme.Surface };
            c.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var p = new Pen(Theme.Mix(Theme.Surface, Theme.Accent, 0.6f), 1.5f)) e.Graphics.DrawEllipse(p, 1, 1, c.Width - 3, c.Height - 3);
            };
            return c;
        }

        private Control BuildSlots()
        {
            var host = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg, Margin = new Padding(0) };
            host.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var heads = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, BackColor = Theme.Bg, Margin = new Padding(0) };
            SlotColumns(heads, 1f);
            heads.Controls.Add(HeadLabel("", 0), 0, 0);
            heads.Controls.Add(HeadLabel("SLOT / PORTA", 16), 1, 0);
            heads.Controls.Add(HeadLabel("IMAGEM", 0), 2, 0);
            heads.Controls.Add(HeadLabel("SITUAÇÃO", 0), 3, 0);
            host.Controls.Add(heads, 0, 0);

            var area = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0) };
            _rowsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
                BackColor = Theme.Bg, Margin = new Padding(0), Padding = new Padding(0)
            };
            _rowsPanel.SizeChanged += (o, e) => FitRowWidths();
            _emptyRows = new Label
            {
                Dock = DockStyle.Fill, BackColor = Theme.Bg, ForeColor = Theme.Dim, Font = Theme.F(10.5f), TextAlign = ContentAlignment.MiddleCenter,
                Text = "Procurando leitores…"
            };
            area.Controls.Add(_rowsPanel);
            area.Controls.Add(_emptyRows);
            host.Controls.Add(area, 0, 1);
            return host;
        }

        /// <summary>Cria o slot de uma porta (linha da lista). As linhas são criadas depois da janela,
        /// então as medidas fixas são ajustadas à escala da tela aqui.</summary>
        private Slot CreateSlot(int number, string readerId)
        {
            float k = Theme.Scale(this);
            Func<int, int> S = v => (int)Math.Round(v * k);
            var s = new Slot { Number = number, Name = "Slot " + number, ReaderId = readerId, Phase = Phase.Init };
            s.Row = new Card { Height = S(72), Margin = new Padding(0, 0, 0, S(8)), Padding = new Padding(S(16), S(8), S(14), S(8)) };
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, BackColor = Theme.Surface, Margin = new Padding(0) };
            SlotColumns(t, k);
            s.Badge = new Badge { Number = number.ToString(), Anchor = AnchorStyles.Left, Margin = new Padding(0), Size = new Size(S(40), S(40)) };
            s.Reader = new Picker { Dock = DockStyle.Fill, Glyph = Glyphs.Sd, Margin = new Padding(0, 0, S(12), 0) };
            s.Image = new Picker { Dock = DockStyle.Fill, Glyph = Glyphs.File, Placeholder = "Escolher imagem…", RightGlyph = Glyphs.Folder, Margin = new Padding(0, 0, S(16), 0) };
            s.View = new SlotStatus { Dock = DockStyle.Fill, Margin = new Padding(0, S(2), S(12), 0) };
            s.Action = new FlatButton("Iniciar", ButtonKind.Secondary, Glyphs.Play) { Dock = DockStyle.Fill, Margin = new Padding(0, S(3), 0, S(3)) };
            var slot = s;
            s.Reader.Click += (o, e) => ShowReaderMenu(slot);
            s.Image.Click += (o, e) => { if (IsBusy(slot)) return; var f = PickImage(slot.ImagePath); if (f != null) SetSlotImage(slot, f); };
            s.Image.MouseUp += (o, e) =>
            {
                if (e.Button != MouseButtons.Right || IsBusy(slot) || string.IsNullOrEmpty(slot.ImagePath)) return;
                var m = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Theme.F(9.5f) };
                m.Items.Add("Limpar imagem deste slot", null, (a, b) => SetSlotImage(slot, ""));
                m.Show(slot.Image, e.Location);
            };
            EnableDrop(s.Image, f => { if (!IsBusy(slot)) SetSlotImage(slot, f); });
            s.Action.Click += (o, e) => SlotAction(slot);
            t.Controls.Add(s.Badge, 0, 0);
            t.Controls.Add(s.Reader, 1, 0);
            t.Controls.Add(s.Image, 2, 0);
            t.Controls.Add(s.View, 3, 0);
            t.Controls.Add(s.Action, 4, 0);
            s.Row.Controls.Add(t);
            s.Row.Visible = false;
            _slots.Add(s);
            _rowsPanel.Controls.Add(s.Row);
            SetSlotImage(s, "");
            return s;
        }

        /// <summary>Menor número ainda não usado por nenhuma porta conhecida.</summary>
        private int FreeNumber()
        {
            int n = 1;
            var used = new HashSet<int>(_slots.Select(x => x.Number));
            while (used.Contains(n)) n++;
            return n;
        }

        /// <summary>Mostra só as portas com leitor/pendrive conectado (ou em uso), em ordem de número.</summary>
        private void LayoutRows()
        {
            var visible = _slots.Where(IsVisible).OrderBy(x => x.Number).ToList();
            _rowsPanel.SuspendLayout();
            for (int i = 0; i < visible.Count; i++) _rowsPanel.Controls.SetChildIndex(visible[i].Row, i);
            foreach (var x in _slots) if (x.Row.Visible != IsVisible(x)) x.Row.Visible = IsVisible(x);
            FitRowWidths();
            _rowsPanel.ResumeLayout(true);
            if (!_firstScan) _emptyRows.Text = "Nenhum leitor de cartão ou pendrive conectado.\r\nConecte um leitor em qualquer porta USB: ele aparece aqui sozinho.";
            _emptyRows.Visible = visible.Count == 0;
            _rowsPanel.Visible = visible.Count > 0;
        }

        private static bool IsVisible(Slot s)
        {
            return s.Current != null || s.Phase == Phase.Running || s.Phase == Phase.Countdown;
        }

        private void FitRowWidths()
        {
            if (_rowsPanel == null) return;
            // Largura fixa pela área visível: com barra vertical, desconta a barra (evita a barra horizontal).
            int need = 0;
            foreach (var x in _slots) if (x.Row.Visible) need += x.Row.Height + x.Row.Margin.Vertical;
            int w = _rowsPanel.Width - (need > _rowsPanel.Height ? SystemInformation.VerticalScrollBarWidth : 0) - 2;
            if (w <= 0) return;
            foreach (var x in _slots) if (x.Row.Width != w) x.Row.Width = w;
        }

        private static void SlotColumns(TableLayoutPanel t, float k)
        {
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56 * k));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320 * k));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112 * k));
        }

        private static Label HeadLabel(string text, int left)
        {
            return new Label { Text = text, Font = Theme.F(8f, FontStyle.Bold), ForeColor = Theme.Faint, AutoSize = true, Margin = new Padding(left, 4, 0, 0), BackColor = Theme.Bg };
        }

        private Control BuildActions()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Bg, Margin = new Padding(0, 2, 0, 6) };
            _btnStartAll = new FlatButton("Iniciar todos", ButtonKind.Primary, Glyphs.Play, 11f) { Size = new Size(184, 44), Margin = new Padding(0, 0, 10, 0) };
            _btnStartAll.Click += (s, e) => StartAll();
            _btnCancelAll = new FlatButton("Parar todos", ButtonKind.Danger, Glyphs.Stop) { Height = 44, Enabled = false, Margin = new Padding(0, 0, 26, 0) };
            _btnCancelAll.Click += (s, e) => CancelAll();
            _tBench = new Toggle("Modo bancada (grava ao inserir o cartão)", false) { Margin = new Padding(0, 6, 26, 0) };
            _tBench.CheckedChanged += (s, e) => OnBenchToggled();
            _btnLogs = new FlatButton("Registros", ButtonKind.Secondary, Glyphs.Log) { Height = 44 };
            _btnLogs.Click += (s, e) => { Directory.CreateDirectory(LogDir); try { Process.Start("explorer.exe", LogDir); } catch (Exception ex) { Log("Não foi possível abrir a pasta: " + ex.Message); } };
            _btnRecover = new FlatButton("Recuperar arquivos", ButtonKind.Secondary, "\uE81C") { Height = 44, Margin = new Padding(8, 0, 0, 0) };
            _btnRecover.Click += (s, e) => OpenRecovery();
            bar.Controls.AddRange(new Control[] { _btnStartAll, _btnCancelAll, _tBench, _btnLogs, _btnRecover });
            return bar;
        }

        private Control BuildLog()
        {
            var card = new Card { Dock = DockStyle.Fill, Fill = Theme.LogBg, BackColor = Theme.LogBg, Margin = new Padding(0), Padding = new Padding(14, 10, 6, 10) };
            _log = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9f), BackColor = Theme.LogBg, ForeColor = Theme.Dim, TabStop = false
            };
            card.Controls.Add(_log);
            return card;
        }

        private void EnableDrop(Control c, Action<string> onFile)
        {
            c.AllowDrop = true;
            c.DragEnter += (s, e) => { e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; };
            c.DragDrop += (s, e) =>
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0 && File.Exists(files[0])) onFile(files[0]);
            };
        }

        private string PickImage(string current)
        {
            using (var d = new OpenFileDialog { Filter = "Imagens de disco (*.img;*.bin;*.iso)|*.img;*.bin;*.iso|Todos os arquivos (*.*)|*.*", Title = "Selecionar imagem" })
            {
                try { if (!string.IsNullOrEmpty(current) && File.Exists(current)) d.InitialDirectory = Path.GetDirectoryName(current); } catch { }
                return d.ShowDialog(this) == DialogResult.OK ? d.FileName : null;
            }
        }

        private static void DescribeImage(string path, out string title, out string sub)
        {
            title = Path.GetFileName(path);
            string size = "";
            try { size = File.Exists(path) ? Fmt.Bytes(new FileInfo(path).Length) + "  ·  " : "arquivo não encontrado  ·  "; } catch { }
            sub = size + Path.GetDirectoryName(path);
        }

        private void SetDefaultImage(string path)
        {
            _defaultImagePath = path ?? "";
            if (_defaultImagePath.Length == 0) { _defaultImage.Set("", "", true); _tip.SetToolTip(_defaultImage, null); }
            else
            {
                string t, s;
                DescribeImage(_defaultImagePath, out t, out s);
                _defaultImage.Set(t, "Imagem padrão  ·  " + s, false);
                _tip.SetToolTip(_defaultImage, _defaultImagePath);
            }
            UpdateProtectedPaths();
        }

        private void SetSlotImage(Slot s, string path)
        {
            s.ImagePath = path ?? "";
            if (s.ImagePath.Length == 0) { s.Image.Set("", "", true); _tip.SetToolTip(s.Image, null); }
            else
            {
                string t, sub;
                DescribeImage(s.ImagePath, out t, out sub);
                s.Image.Set(t, sub, false);
                _tip.SetToolTip(s.Image, s.ImagePath);
            }
            UpdateProtectedPaths();
        }

        private void ApplyDefaultImage()
        {
            foreach (var s in _slots) if (!IsBusy(s)) SetSlotImage(s, _defaultImagePath);
            SaveConfig();
        }

        private void UpdateProtectedPaths()
        {
            var list = new List<string> { Environment.GetEnvironmentVariable("SystemDrive") + "\\", Application.ExecutablePath, _defaultImagePath };
            list.AddRange(_slots.Select(s => s.ImagePath));
            _protPaths = list.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        }

        private static bool IsBusy(Slot s) { return s.Phase == Phase.Running || s.Phase == Phase.Countdown; }

        // ================================================================== Portas
        private void ShowReaderMenu(Slot slot)
        {
            if (IsBusy(slot)) return;
            var m = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Theme.F(9.5f), ShowImageMargin = false };
            m.Items.Add(new ToolStripMenuItem(slot.Name + (slot.Current != null ? "  ·  " + slot.Current : "")) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());
            bool canRead = slot.Current != null && slot.Current.MediaPresent && (slot.Phase == Phase.Ready || slot.Phase == Phase.Done);
            var read = new ToolStripMenuItem("Ler cartão para arquivo .img…") { Enabled = canRead };
            read.Click += (a, b) => StartRead(slot);
            m.Items.Add(read);
            m.Items.Add(new ToolStripSeparator());
            var ren = new ToolStripMenuItem("Renomear slot…");
            ren.Click += (a, b) =>
            {
                var name = InputDialog.Ask(this, "Renomear slot", "Nome do slot (ex.: Hub A – porta 1):", slot.Name, 24);
                if (!string.IsNullOrEmpty(name)) { slot.Name = name; RefreshSlotView(slot); SaveConfig(); }
            };
            m.Items.Add(ren);
            var num = new ToolStripMenuItem("Trocar número…");
            num.Click += (a, b) => ChangeNumber(slot);
            m.Items.Add(num);
            var old = _slots.Where(x => x.Current == null && !IsBusy(x)).ToList();
            var forget = new ToolStripMenuItem(old.Count == 0 ? "Esquecer portas desconectadas (nenhuma)" : "Esquecer portas desconectadas (" + old.Count + ")…") { Enabled = old.Count > 0 };
            forget.Click += (a, b) => ForgetDisconnected();
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(forget);
            m.Show(slot.Reader, new Point(0, slot.Reader.Height + 2));
        }

        /// <summary>Dá outro número ao slot; se o número já for de outra porta, os dois trocam.</summary>
        private void ChangeNumber(Slot slot)
        {
            var txt = InputDialog.Ask(this, "Trocar número", "Novo número (se for de outra porta, as duas trocam):", slot.Number.ToString(), 3);
            int n;
            if (string.IsNullOrEmpty(txt) || !int.TryParse(txt.Trim(), out n) || n < 1 || n > 999 || n == slot.Number) return;
            var other = _slots.FirstOrDefault(x => x.Number == n);
            if (other != null && IsBusy(other)) { Warn("O número " + n + " é de um slot em uso agora. Tente quando ele terminar."); return; }
            int oldNumber = slot.Number;
            string msg = slot.Name + " (" + slot.ReaderLabel + ") agora é o número " + n
                       + (other != null ? "; " + other.Name + " (" + other.ReaderLabel + ") passou para o número " + oldNumber : "") + ".";
            if (other != null) SetNumber(other, oldNumber);
            SetNumber(slot, n);
            LayoutRows();
            SaveConfig();
            Log(msg);
        }

        private void SetNumber(Slot s, int n)
        {
            if (s.Name == "Slot " + s.Number) s.Name = "Slot " + n;   // nome padrão acompanha o número
            s.Number = n;
            s.Badge.Number = n.ToString();
            s.Badge.Invalidate();
            RefreshSlotView(s);
        }

        private void ForgetDisconnected()
        {
            var old = _slots.Where(x => x.Current == null && !IsBusy(x)).OrderBy(x => x.Number).ToList();
            if (old.Count == 0) return;
            string list = string.Join("\n", old.Take(15).Select(x => x.Name + (x.ReaderLabel.Length > 0 ? "  ·  " + x.ReaderLabel : ""))) + (old.Count > 15 ? "\n… e mais " + (old.Count - 15) : "");
            if (ModernDialog.Show(this, "Esquecer portas desconectadas",
                    "Estas portas estão sem leitor ou pendrive agora. Esquecer libera os números e apaga nome e imagem delas; se algo for conectado nelas de novo, entram como portas novas.\n\n" + list,
                    new[] { "Esquecer", "Cancelar" }, 1, Theme.Warning, "") != 0) return;
            foreach (var x in old)
            {
                _slots.Remove(x);
                _rowsPanel.Controls.Remove(x.Row);
                x.Row.Dispose();
            }
            LayoutRows();
            UpdateProtectedPaths();
            SaveConfig();
            Log(old.Count + " porta(s) desconectada(s) esquecida(s).");
        }

        // ================================================================== Varredura periódica
        private void StartPoller()
        {
            _poller = new Thread(() =>
            {
                while (!_closing)
                {
                    List<DiskInfo> list = null;
                    HashSet<int> prot = null;
                    string error = null;
                    try
                    {
                        list = _provider.Enumerate();
                        prot = _provider.ProtectedDisks(_protPaths);
                    }
                    catch (Exception ex) { error = ex.Message; }
                    if (_closing) break;
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (error != null) { Log("Erro ao listar leitores: " + error); return; }
                            ApplyScan(list.Where(d => !prot.Contains(d.Number)).ToList());
                        }));
                    }
                    catch (InvalidOperationException) { break; }
                    _pollNow.WaitOne(PollIntervalMs);
                }
            }) { IsBackground = true, Name = "Varredura de leitores" };
            _poller.Start();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            const int WM_DEVICECHANGE = 0x0219;
            if (m.Msg == WM_DEVICECHANGE) _pollNow.Set();
        }

        private void ApplyScan(List<DiskInfo> readers)
        {
            // Quando um leitor acaba de ser conectado, o Windows às vezes ainda não informa as portas USB e a
            // listagem cai na contingência (discos identificados só pelo número). Aplicar essa listagem criaria
            // slots "fantasmas" e faria os slots reais perderem o leitor por um instante. Ela só é usada se
            // persistir (computador em que a listagem por porta nunca funciona).
            if (readers.Count > 0 && readers.All(r => r.ReaderId.StartsWith("DISCO", StringComparison.Ordinal)))
            {
                if (_fallbackSince == null) _fallbackSince = DateTime.Now;
                if ((DateTime.Now - _fallbackSince.Value).TotalMilliseconds < FallbackScanMs) { _pollNow.Set(); return; }
            }
            else _fallbackSince = null;

            var oldIds = new HashSet<string>(_readers.Select(r => r.ReaderId));
            _readers = readers;

            // Toda porta nova com leitor ou pendrive vira um slot, com o menor número livre.
            // O número e o nome ficam salvos: a porta volta igual quando o dispositivo é reconectado.
            bool added = false;
            foreach (var r in readers)
            {
                if (_slots.Any(x => x.ReaderId == r.ReaderId)) continue;
                var ns = CreateSlot(FreeNumber(), r.ReaderId);
                // Porta nova com o programa aberto conta como dispositivo recém-conectado (no modo bancada, grava sozinha).
                // Na abertura do programa, o que já estava conectado não grava sozinho.
                if (!_firstScan) ns.Phase = Phase.Missing;
                ns.ReaderLabel = r.DisplayName + (r.Location.Length > 0 ? " · " + r.Location : "");
                SetSlotImage(ns, _defaultImagePath);
                added = true;
                if (!_firstScan) Log(ns.Name + ": porta nova · " + ns.ReaderLabel + ".");
            }
            if (added) SaveConfig();

            if (_firstScan)
            {
                _firstScan = false;
                Log(readers.Count == 0 ? "Nenhum leitor de cartão encontrado." :
                    readers.Count + " leitor(es) encontrado(s): " + string.Join("; ", readers.Select(r => r.ToString())));
            }
            else
            {
                foreach (var r in readers.Where(r => !oldIds.Contains(r.ReaderId)))
                {
                    var owner = _slots.FirstOrDefault(s => s.ReaderId == r.ReaderId);
                    Log((owner != null ? owner.Name + ": " : "") + "conectado · " + r);
                }
            }

            foreach (var s in _slots)
            {
                var cur = readers.FirstOrDefault(r => r.ReaderId == s.ReaderId);
                s.Current = cur;
                bool present = cur != null, media = present && cur.MediaPresent;
                if (present) s.ReaderLabel = cur.DisplayName + (cur.Location.Length > 0 ? " · " + cur.Location : "");

                switch (s.Phase)
                {
                    case Phase.Running:
                        break;
                    case Phase.Countdown:
                        if (!media) { s.Phase = present ? Phase.Empty : Phase.Missing; Log(s.Name + ": cartão removido antes de iniciar."); }
                        else if (s.CountdownDisk != null && (cur.Number != s.CountdownDisk.Number || cur.Size != s.CountdownDisk.Size ||
                                 (cur.MediaChangeCount >= 0 && s.CountdownDisk.MediaChangeCount >= 0 && cur.MediaChangeCount != s.CountdownDisk.MediaChangeCount)))
                        {
                            // Cartão trocado durante a contagem: a contagem recomeça para o cartão novo.
                            var other = DiskOwner(cur.Number, s);
                            if (other != null)
                            {
                                s.Phase = Phase.Ready; s.Fresh = false;
                                Log(s.Name + ": contagem cancelada – o disco " + cur.Number + " já está em uso pelo " + other.Name + ".");
                                break;
                            }
                            s.CountdownEnd = DateTime.Now.AddSeconds(_countdownSeconds);
                            s.CountdownDisk = cur;
                            Log(s.Name + ": cartão trocado durante a contagem; contagem reiniciada (" + cur.CardText + ").");
                        }
                        break;
                    case Phase.Done:
                        if (!media) s.Phase = present ? Phase.Empty : Phase.Missing;
                        else if (cur.MediaChangeCount >= 0 && s.DoneChangeCount >= 0 && cur.MediaChangeCount != s.DoneChangeCount)
                        {
                            // Cartão trocado sem passar por "vazio": por segurança, não inicia sozinho.
                            s.Phase = Phase.Ready; s.Fresh = false;
                        }
                        break;
                    case Phase.Empty:
                    case Phase.Missing:
                        if (!present) s.Phase = Phase.Missing;
                        else if (!media) s.Phase = Phase.Empty;
                        else NewCard(s);
                        break;
                    case Phase.Ready:
                        if (!present) s.Phase = Phase.Missing;
                        else if (!media) s.Phase = Phase.Empty;
                        break;
                    default: // Init
                        s.Phase = !present ? Phase.Missing : !media ? Phase.Empty : Phase.Ready;
                        s.Fresh = false;
                        break;
                }
                RefreshSlotView(s);
            }
            LayoutRows();
            UpdateHeader();
            DiskWatch.Raise(readers);
        }

        private static readonly string[][] StepTexts =
        {
            new[] { "Formatar", "Apagar tudo", "Gravar imagem", "Verificar após gravar" },
            new[] { "Formatar", "Apagar tudo", "Gravar imagem", "Verificar" },
            new[] { "Formatar", "Apagar tudo", "Gravar", "Verificar" },
        };

        private void FitSteps(FlowLayoutPanel steps)
        {
            if (_tFormat == null || _tWipe == null || _tWrite == null || _tVerify == null) return;
            foreach (var texts in StepTexts)
            {
                _tFormat.SetLabel(texts[0]); _tWipe.SetLabel(texts[1]); _tWrite.SetLabel(texts[2]); _tVerify.SetLabel(texts[3]);
                int need = steps.Padding.Horizontal;
                foreach (Control c in steps.Controls) need += c.Width + c.Margin.Horizontal;
                if (need <= steps.ClientSize.Width) return;
            }
        }

        private void NewCard(Slot s)
        {
            s.Phase = Phase.Ready;
            s.Fresh = true;
            Log(s.Name + ": cartão inserido (" + s.Current.CardText + ").");
            if (_bench) BeginCountdown(s);
        }

        /// <summary>Modo bancada: inicia a contagem, a não ser que o slot esteja bloqueado por erro ou o disco já esteja em uso.</summary>
        private void BeginCountdown(Slot s)
        {
            if (s.ErrorHold)
            {
                Log(s.Name + ": não grava sozinho – o slot está bloqueado pelo erro anterior. Clique em Liberar no slot.");
                return;
            }
            var other = DiskOwner(s.Current.Number, s);
            if (other != null)
            {
                s.Fresh = false;
                Log(s.Name + ": não grava sozinho – o disco " + s.Current.Number + " já está em uso pelo " + other.Name + ".");
                return;
            }
            if (s.Current.Size > BenchMaxBytes)
            {
                // Proteção do modo bancada: HD/SSD externo ou cartão grande conectado por engano não é apagado sozinho.
                s.Fresh = false;
                Log(s.Name + ": não grava sozinho – " + Fmt.Bytes(s.Current.Size) + " passa do limite do modo bancada (128 GB). Para gravar, clique em Iniciar no slot.");
                RefreshSlotView(s);
                return;
            }
            s.Phase = Phase.Countdown;
            s.CountdownEnd = DateTime.Now.AddSeconds(_countdownSeconds);
            s.CountdownDisk = s.Current;
        }

        /// <summary>Outro slot que está contando ou trabalhando com o mesmo disco físico (null = nenhum).</summary>
        private Slot DiskOwner(int disk, Slot except)
        {
            return _slots.FirstOrDefault(x => x != except &&
                ((x.Phase == Phase.Running && x.JobDisk == disk) ||
                 (x.Phase == Phase.Countdown && x.CountdownDisk != null && x.CountdownDisk.Number == disk)));
        }

        // ================================================================== Exibição dos slots
        private void RefreshSlotView(Slot s)
        {
            // Campo do leitor
            string sub;
            if (s.Current == null) sub = (s.ReaderLabel.Length > 0 ? s.ReaderLabel + " · " : "") + "nada conectado";
            else sub = s.ReaderLabel + " · " + s.Current.CardText;
            s.Reader.Set(s.Name, sub, false);
            s.Reader.Enabled = !IsBusy(s);
            _tip.SetToolTip(s.Reader, (s.Current != null ? s.Current.ToString() + "\n" : "") + s.ReaderId);
            s.Image.Enabled = !IsBusy(s) && _tWrite.Checked;

            // Situação (fases que não são de execução)
            switch (s.Phase)
            {
                case Phase.Init: SetIdle(s, "Verificando leitor…"); break;
                case Phase.Missing: SetIdle(s, _bench ? "Nada conectado na porta — aguardando (grava ao conectar)" : "Nada conectado na porta"); break;
                case Phase.Empty: SetIdle(s, _bench ? "Aguardando cartão (grava ao inserir)" : "Aguardando cartão"); break;
                case Phase.Ready:
                    SetIdle(s, s.Fresh || !_bench ? "Cartão pronto — clique em Iniciar" : "Cartão no leitor (não grava sozinho) — clique em Iniciar");
                    break;
                case Phase.Countdown:
                    s.RunState = 1;
                    s.Percent = 0;
                    s.StatusText = "Iniciando em " + Math.Max(1, (int)Math.Ceiling((s.CountdownEnd - DateTime.Now).TotalSeconds)) + " s…";
                    break;
            }
            // Bloqueado por erro (modo bancada): o erro continua visível mesmo depois de tirar ou recolocar o cartão.
            if (s.ErrorHold && (s.Phase == Phase.Missing || s.Phase == Phase.Empty || s.Phase == Phase.Ready))
            {
                s.RunState = 3; s.Percent = 0;
                s.StatusText = "Erro no último cartão · clique em Liberar · " + s.HoldReason;
            }

            // Botão de ação
            string text; ButtonKind kind; bool enabled; string glyph;
            if (s.ErrorHold && s.Phase != Phase.Running && s.Phase != Phase.Countdown)
            { text = "Liberar"; kind = ButtonKind.Primary; enabled = true; glyph = Glyphs.Refresh; }
            else switch (s.Phase)
            {
                case Phase.Ready: text = "Iniciar"; kind = ButtonKind.Primary; enabled = true; glyph = Glyphs.Play; break;
                case Phase.Countdown: text = "Cancelar"; kind = ButtonKind.Danger; enabled = true; glyph = Glyphs.Stop; break;
                case Phase.Running: text = "Parar"; kind = ButtonKind.Danger; enabled = true; glyph = Glyphs.Stop; break;
                case Phase.Done:
                    bool media = s.Current != null && s.Current.MediaPresent;
                    if (s.LastWasRead) { text = "Iniciar"; kind = ButtonKind.Secondary; enabled = media; glyph = Glyphs.Play; break; }
                    text = "Repetir"; kind = ButtonKind.Secondary; enabled = media; glyph = Glyphs.Refresh; break;
                default: text = "Iniciar"; kind = ButtonKind.Secondary; enabled = false; glyph = Glyphs.Play; break;
            }
            if (s.Action.Text != text || s.Action.Kind != kind || s.Action.Glyph != glyph) { s.Action.Text = text; s.Action.Kind = kind; s.Action.Glyph = glyph; s.Action.Invalidate(); }
            if (s.Action.Enabled != enabled) s.Action.Enabled = enabled;
            s.Badge.HasDisk = s.Current != null && s.Current.MediaPresent;
            s.Badge.Invalidate();
            UpdateEnabled();
        }

        private static void SetIdle(Slot s, string text)
        {
            s.RunState = 0; s.Percent = 0; s.StatusText = text;
        }

        private void EnsureCounterDate()
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (_counterDate != today) { _counterDate = today; _okToday = 0; _failToday = 0; }
        }

        private void UpdateHeader()
        {
            EnsureCounterDate();
            int running = _slots.Count(s => s.Phase == Phase.Running);
            _summary.Text = (running > 0 ? running + (running == 1 ? " gravando  ·  " : " gravando  ·  ") : "") +
                            "Hoje: " + _okToday + (_okToday == 1 ? " gravado" : " gravados") + "  ·  " + _failToday + (_failToday == 1 ? " falha" : " falhas");
            _benchPill.Visible = _bench;
        }

        private void UpdateEnabled()
        {
            if (_tVerify == null || _btnCancelAll == null) return;
            _tVerify.Enabled = _tWrite.Checked;
            _label.Enabled = _tFormat.Checked;
            if (_tWipe != null) _tWipe.Enabled = _tFormat.Checked;
            _defaultImage.Enabled = _btnApply.Enabled = _tWrite.Checked;
            _btnCancelAll.Enabled = _slots.Any(s => s.Phase == Phase.Running || s.Phase == Phase.Countdown);
            _btnStartAll.Enabled = _slots.Any(s => s.Phase == Phase.Ready);
            foreach (var s in _slots) if (s != null && s.Image != null) s.Image.Enabled = !IsBusy(s) && _tWrite.Checked;
        }

        private void UiTick()
        {
            foreach (var s in _slots)
            {
                if (s.Phase == Phase.Countdown)
                {
                    if (DateTime.Now >= s.CountdownEnd) StartSlot(s, true);
                    else RefreshSlotView(s);
                }
                int state = s.RunState, pct = Math.Max(0, Math.Min(1000, s.Percent));
                string text = s.StatusText;
                if (s.View.State != state || s.View.Percent != pct || s.View.Status != text)
                {
                    s.View.State = state; s.View.Percent = pct; s.View.Status = text;
                    s.View.Invalidate();
                    if (state == 3 || state == 0) _tip.SetToolTip(s.View, text);
                }
                if (s.Badge.State != state) { s.Badge.State = state; s.Badge.Invalidate(); }
                s.Badge.Tick();
                Color stroke = state == 2 ? Theme.Mix(Theme.Surface, Theme.Success, 0.55f) : state == 3 ? Theme.Mix(Theme.Surface, Theme.Danger, 0.55f) : state == 1 ? Theme.Mix(Theme.Surface, Theme.Accent, 0.45f) : Theme.Border;
                if (s.Row.Stroke != stroke) { s.Row.Stroke = stroke; s.Row.Invalidate(); }
            }
            string[] lines = null;
            lock (_logLock)
            {
                if (_pendingLog.Count > 0) { lines = _pendingLog.ToArray(); _pendingLog.Clear(); }
            }
            if (lines != null) _log.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }

        // ================================================================== Ações
        private void SlotAction(Slot s)
        {
            if (s.ErrorHold && s.Phase != Phase.Running && s.Phase != Phase.Countdown)
            {
                ReleaseHold(s);
                return;
            }
            switch (s.Phase)
            {
                case Phase.Ready:
                case Phase.Done:
                    if (s.Current != null && s.Current.MediaPresent) StartWithConfirm(new List<Slot> { s });
                    break;
                case Phase.Countdown:
                    s.Phase = Phase.Ready; s.Fresh = false;
                    Log(s.Name + ": início automático cancelado.");
                    RefreshSlotView(s);
                    break;
                case Phase.Running:
                    if (s.Cts != null && !s.Cts.IsCancellationRequested) { s.Cts.Cancel(); Log(s.Name + ": cancelamento solicitado."); }
                    break;
            }
        }

        /// <summary>Operador viu o erro: o slot volta ao automático. Cartão novo já no leitor começa a contagem.</summary>
        private void ReleaseHold(Slot s)
        {
            s.ErrorHold = false; s.HoldReason = "";
            Log(s.Name + ": liberado após o erro.");
            if (_bench && s.Phase == Phase.Ready && s.Fresh && s.Current != null && s.Current.MediaPresent) BeginCountdown(s);
            RefreshSlotView(s);
            UpdateHeader();
        }

        private void StartAll()
        {
            var ready = _slots.Where(s => s.Phase == Phase.Ready).ToList();
            if (ready.Count == 0) { Warn("Nenhum slot com cartão pronto."); return; }
            StartWithConfirm(ready);
        }

        private void CancelAll()
        {
            foreach (var s in _slots)
            {
                if (s.Phase == Phase.Countdown) { s.Phase = Phase.Ready; s.Fresh = false; RefreshSlotView(s); }
                else if (s.Phase == Phase.Running && s.Cts != null) s.Cts.Cancel();
            }
            Log("Parar todos: cancelamento solicitado.");
        }

        private JobOptions CurrentOptions()
        {
            return new JobOptions { Format = _tFormat.Checked, Wipe = _tFormat.Checked && _tWipe.Checked, Write = _tWrite.Checked, Verify = _tWrite.Checked && _tVerify.Checked, Label = _label.Box.Text.Trim() };
        }

        /// <summary>Confere se o slot pode começar. Retorna null se pode, ou o motivo.</summary>
        private string CheckSlot(Slot s, JobOptions o)
        {
            if (!o.Format && !o.Write) return "ative ao menos uma etapa (formatar e/ou gravar imagem)";
            var d = s.Current;
            if (d == null || !d.MediaPresent) return "não há cartão no leitor";
            if (_provider.ProtectedDisks(_protPaths).Contains(d.Number)) return "o disco contém o Windows, o programa ou a imagem e não pode ser gravado";
            if (o.Write)
            {
                if (s.ImagePath.Length == 0) return "escolha a imagem";
                if (!File.Exists(s.ImagePath)) return "arquivo de imagem não encontrado: " + s.ImagePath;
                if (new FileInfo(s.ImagePath).Length == 0) return "arquivo de imagem vazio";
            }
            if (o.Format)
            {
                if (d.SectorSize != 512) return "o cartão usa setor de " + d.SectorSize + " bytes; a formatação SD exige 512";
                try
                {
                    string err;
                    var layout = SdLayout.Compute(d.Size / 512);
                    SdFormatter.ValidateLabel(o.Label, layout.Kind, out err);
                    if (err != null) return err;
                }
                catch (Exception ex) { return ex.Message; }
            }
            return null;
        }

        /// <summary>Lê o início do cartão (sem travar nada) e guarda a identidade dele.</summary>
        private CardIdentity CaptureIdentity(Slot s)
        {
            var disk = s.Current;
            if (disk == null || !disk.MediaPresent) throw new IOException("não há cartão no leitor");
            using (var dev = _provider.OpenForRead(disk))
            {
                int n = (int)Math.Min(CardIdentity.HeadBytes, dev.Length / dev.SectorSize * dev.SectorSize);
                var head = new byte[n];
                dev.Read(0, head, n);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return new CardIdentity { Disk = disk, ReaderId = s.ReaderId, HeadLength = n, HeadSha = Fmt.Hex(sha.ComputeHash(head)) };
            }
        }

        private void StartWithConfirm(List<Slot> slots)
        {
            var o = CurrentOptions();
            foreach (var s in slots)
            {
                string err = CheckSlot(s, o);
                if (err != null) { Warn(s.Name + ": " + err + "."); return; }
            }
            // Guarda a identidade de cada cartão ANTES de mostrar a confirmação: é este cartão que será gravado.
            var ids = new Dictionary<Slot, CardIdentity>();
            Cursor = Cursors.WaitCursor;
            try
            {
                foreach (var s in slots)
                {
                    try { ids[s] = CaptureIdentity(s); }
                    catch (Exception ex) { Warn(s.Name + ": não foi possível ler o cartão para identificá-lo – " + ex.Message + "."); return; }
                }
            }
            finally { Cursor = Cursors.Default; }
            var sb = new StringBuilder();
            sb.AppendLine("Todos os dados destes cartões serão apagados.");
            sb.AppendLine();
            slots = slots.OrderBy(x => x.Number).ToList();
            if (slots.Count <= 8)
            {
                foreach (var s in slots)
                {
                    sb.Append(s.Name + ":  " + s.Current.DisplayName + " · " + s.Current.CardText);
                    if (o.Write) sb.Append("\n            → " + Path.GetFileName(s.ImagePath));
                    sb.AppendLine();
                }
            }
            else
            {
                // Muitos slots: uma linha por slot para o aviso caber na tela.
                foreach (var s in slots.Take(20))
                    sb.AppendLine(s.Name + "  ·  " + s.Current.CardText + (o.Write ? "  →  " + Path.GetFileName(s.ImagePath) : ""));
                if (slots.Count > 20) sb.AppendLine("… e mais " + (slots.Count - 20) + " slot(s)");
            }
            sb.AppendLine();
            sb.Append("Etapas: " + StepsText(o));
            // Título e botão dizem o que vai acontecer (só formatar não é "gravação").
            string what = o.Write ? "gravar" : "formatar";
            if (ModernDialog.Show(this, o.Write ? "Confirmar gravação" : "Confirmar formatação", sb.ToString(),
                                  new[] { "Apagar e " + what, "Cancelar" }, 0, Theme.Warning, "") != 0) return;
            SaveConfig();
            foreach (var s in slots)
            {
                if (s.Phase != Phase.Ready && s.Phase != Phase.Done)
                {
                    // Mudou enquanto o diálogo estava aberto (cartão removido, slot em uso etc.).
                    Log(s.Name + ": cartão removido ou slot ocupado depois da confirmação; nada foi gravado.");
                    continue;
                }
                string why = ids[s].QuickMismatch(s.ReaderId, s.Current);
                if (why != null) { RefuseSwapped(s, why); continue; }
                StartSlot(s, false, o, ids[s]);
            }
        }

        /// <summary>Cartão diferente do confirmado: não grava e mostra o motivo no slot.</summary>
        private void RefuseSwapped(Slot s, string why)
        {
            s.LastWasRead = false;
            s.Phase = Phase.Done; s.DoneOk = false;
            s.DoneChangeCount = s.Current != null ? s.Current.MediaChangeCount : -1;
            s.RunState = 3; s.Percent = 0;
            s.StatusText = "Cartão trocado após confirmar · nada foi gravado";
            Log(s.Name + ": NÃO GRAVADO – o cartão no slot não é o que foi confirmado (" + why + ").");
            SystemSounds.Hand.Play();
            RefreshSlotView(s);
            UpdateHeader();
        }

        private static string StepsText(JobOptions o)
        {
            return string.Join("  →  ", new[] { o.Wipe ? "apagar tudo (zeros no dispositivo inteiro)" : null, o.Format ? "formatar (rótulo " + (o.Label.Length > 0 ? o.Label : "sem rótulo") + ")" : null, o.Write ? "gravar imagem" : null, o.Verify ? "verificar" : null }.Where(x => x != null));
        }

        private void StartSlot(Slot s, bool auto, JobOptions o = null, CardIdentity id = null)
        {
            o = o ?? CurrentOptions();
            string err = CheckSlot(s, o);
            if (err != null)
            {
                if (!auto) { Warn(s.Name + ": " + err + "."); return; }
                s.Phase = Phase.Done; s.DoneOk = false; s.DoneChangeCount = s.Current != null ? s.Current.MediaChangeCount : -1;
                s.RunState = 3; s.Percent = 0; s.StatusText = "Não iniciado: " + err + " · remova o cartão";
                Log(s.Name + ": não iniciado – " + err + ".");
                Hold(s, "não iniciado – " + err);
                RefreshSlotView(s);
                return;
            }
            var busy = s.Current != null ? DiskOwner(s.Current.Number, s) : null;
            if (busy != null)
            {
                string why = "o disco " + s.Current.Number + " já está em uso pelo " + busy.Name;
                if (!auto) { Warn(s.Name + ": " + why + "."); return; }
                s.Phase = Phase.Ready; s.Fresh = false;
                Log(s.Name + ": não iniciado – " + why + ".");
                RefreshSlotView(s);
                return;
            }
            if (id == null)
            {
                // Início automático (modo bancada): a identidade é a do cartão que acabou de ser inserido.
                try { id = CaptureIdentity(s); }
                catch (Exception ex)
                {
                    s.Phase = Phase.Done; s.DoneOk = false; s.DoneChangeCount = s.Current != null ? s.Current.MediaChangeCount : -1;
                    var e = ErrorClass.Classify(ex.Message);
                    s.RunState = 3; s.Percent = 0; s.StatusText = "Não iniciado: cartão ilegível – " + e.Title + " · remova o cartão";
                    Log(string.Format("{0}: não iniciado – não foi possível ler o cartão para identificá-lo [{1}] – {2} → {3}", s.Name, e.Title, ex.Message, e.Action));
                    Hold(s, "cartão ilegível – " + e.Title);
                    RefreshSlotView(s);
                    return;
                }
            }
            var disk = id.Disk;
            s.LastWasRead = false;
            s.ErrorHold = false; s.HoldReason = "";
            s.LastError = null; s.UsbEvent = 0; s.Stage = "";
            s.JobDisk = disk.Number;
            s.Phase = Phase.Running;
            s.JobChangeCount = disk.MediaChangeCount;
            s.Cts = new CancellationTokenSource();
            s.RunState = 1; s.Percent = 0; s.StatusText = "Preparando…";
            RefreshSlotView(s);
            UpdateHeader();
            Log(string.Format("{0}: início{1} – {2} · {3} · {4}", s.Name, auto ? " automático" : "", disk.DisplayName, disk.CardText, StepsText(o)));
            if (!_sim) Native.SetThreadExecutionState(0x80000000 | 0x00000001); // impede suspensão durante a gravação
            var token = s.Cts.Token;
            string image = s.ImagePath;
            Task.Factory.StartNew(() => RunJob(s, id, image, o, token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ContinueWith(t => { try { BeginInvoke((Action)(() => OnJobDone(s))); } catch (InvalidOperationException) { } });
        }

        private const int UsbWindowSeconds = 15;
        private int _usbEvents;

        private static string ErrorStatus(Slot s)
        {
            return "Erro " + s.Stage + ": " + s.LastError.Title + " · " + s.LastError.Short;
        }

        /// <summary>
        /// Falhas de dispositivo (sumiu, travou, erro de comunicação) em dois ou mais slots num intervalo curto não são
        /// defeito de cada cartão: o hub ou a alimentação USB caiu e levou todos os leitores. Reclassifica o grupo.
        /// </summary>
        private void GroupUsbFailure(Slot s)
        {
            if (!s.LastError.DeviceSide) return;
            var near = _slots.Where(x => x != s && x.LastError != null && x.LastError.DeviceSide && !x.DoneOk &&
                                         Math.Abs((x.LastErrorTime - s.LastErrorTime).TotalSeconds) <= UsbWindowSeconds).ToList();
            if (near.Count == 0) return;
            int ev = near.Select(x => x.UsbEvent).FirstOrDefault(n => n > 0);
            bool isNew = ev == 0;
            if (isNew) ev = ++_usbEvents;
            var group = near.Concat(new[] { s }).ToList();
            var usb = ErrorClass.Describe(ErrorKind.UsbGeneral);
            foreach (var x in group)
            {
                bool changed = x.UsbEvent != ev;
                x.UsbEvent = ev;
                x.LastError = ErrorClass.Describe(ErrorKind.UsbGeneral);
                if (x.Phase == Phase.Done || x.ErrorHold)
                {
                    x.StatusText = ErrorStatus(x) + (x == s ? "" : " · remova o cartão");   // o slot atual recebe o sufixo logo depois
                    if (x.ErrorHold) x.HoldReason = usb.Title + " " + x.Stage;
                }
                if (changed && !isNew) Log(x.Name + ": também caiu na queda geral do USB.");
                RefreshSlotView(x);
            }
            if (isNew)
                Log(string.Format("QUEDA GERAL DO USB às {0:HH:mm:ss}: {1} caíram juntos → {2}",
                    group.Min(x => x.LastErrorTime), string.Join(", ", group.OrderBy(x => x.Name).Select(x => x.Name)), usb.Action));
        }

        /// <summary>Modo bancada: depois de uma falha o slot não grava sozinho até o operador clicar em Liberar.</summary>
        private void Hold(Slot s, string reason)
        {
            if (!_bench) return;
            s.ErrorHold = true;
            s.HoldReason = reason;
            Log(s.Name + ": bloqueado após o erro – não grava sozinho até clicar em Liberar no slot.");
        }

        private void OnJobDone(Slot s)
        {
            bool cancelled = s.Cts != null && s.Cts.IsCancellationRequested;
            s.Phase = Phase.Done;
            s.JobDisk = -1;
            s.DoneOk = s.RunState == 2;
            if (!s.DoneOk && !cancelled && s.LastError != null && !s.LastWasRead) GroupUsbFailure(s);
            if (!s.DoneOk && !cancelled)
            {
                string reason = s.LastError != null && !s.LastWasRead ? s.LastError.Title + " " + s.Stage : s.StatusText;
                Hold(s, reason.Length > 90 ? reason.Substring(0, 90) + "…" : reason);
            }
            s.DoneChangeCount = s.JobChangeCount;
            EnsureCounterDate();
            if (s.DoneOk) _okToday++; else _failToday++;
            s.StatusText = s.StatusText + " · remova o cartão";
            if (_slots.All(x => x.Phase != Phase.Running) && !_sim) Native.SetThreadExecutionState(0x80000000);
            if (s.DoneOk) SystemSounds.Asterisk.Play(); else SystemSounds.Hand.Play();
            SaveConfig();
            RefreshSlotView(s);
            UpdateHeader();
            _pollNow.Set();
        }

        private void RunJob(Slot s, CardIdentity id, string image, JobOptions o, CancellationToken ct)
        {
            var disk = id.Disk;
            string tag = s.Name + " (disco " + disk.Number + ")";
            var sw = Stopwatch.StartNew();
            try
            {
                // Última conferência de identidade, imediatamente antes de travar a unidade: leitor, tamanho,
                // contador de troca de mídia e o SHA-256 do início do cartão. Vale também para leitores sem número de série.
                s.Stage = "ao conferir o cartão";
                s.StatusText = "Conferindo o cartão…";
                using (var chk = _provider.OpenForRead(disk))
                {
                    var head = new byte[id.HeadLength];
                    chk.Read(0, head, id.HeadLength);
                    string now;
                    using (var sha = System.Security.Cryptography.SHA256.Create()) now = Fmt.Hex(sha.ComputeHash(head));
                    if (now != id.HeadSha)
                        throw new IOException("cartão trocado após confirmar (o início do cartão mudou) · nada foi gravado");
                }
                s.Stage = "ao travar a unidade";
                s.StatusText = "Preparando (travando unidade)…";
                using (var dev = _provider.OpenForWrite(disk))
                {
                    // Antes de apagar o cartão: imagem maior que o cartão só é aceita se o excedente for só zeros.
                    if (o.Write)
                    {
                        long fl = new FileInfo(image).Length;
                        if (fl > dev.Length)
                        {
                            s.StatusText = "Conferindo o final da imagem…";
                            using (var fs = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read))
                                if (!ImageJob.RangeIsZero(fs, dev.Length, fl, ct))
                                    throw new IOException(string.Format("a imagem ({0}) é maior que o cartão ({1}) e o excedente contém dados. Nada foi gravado.", Fmt.Bytes(fl), Fmt.Bytes(dev.Length)));
                        }
                    }
                    if (o.Format)
                    {
                        if (o.Wipe)
                        {
                            s.Stage = "ao apagar tudo";
                            var tw = Stopwatch.StartNew();
                            ImageJob.WipeZeros(dev, (done, total) => Progress(s, "Apagando tudo", done, total, tw), ct);
                            Log(string.Format("{0}: apagado por completo ({1} em zeros) em {2}.", tag, Fmt.Bytes(dev.Length), Elapsed(tw.Elapsed)));
                        }
                        s.Stage = "na formatação";
                        s.StatusText = "Formatando…";
                        var plan = SdFormatter.Format(dev, o.Label, p => s.Percent = (int)(p * 1000), ct);
                        string v = SdFormatter.VerifyFormat(dev, plan, ct);
                        if (v != null) throw new IOException("Formatação não confere na releitura: " + v);
                        var l = plan.Layout;
                        Log(string.Format("{0}: formatado {1}, partição no setor {2}, {3} clusters, rótulo \"{4}\".", tag, l.Description, l.PartitionStart, l.ClusterCount, o.Label));
                    }
                    if (o.Write)
                    {
                        string name = Path.GetFileName(image);
                        long fileLen = new FileInfo(image).Length;
                        s.Stage = "na gravação";
                        var t0 = Stopwatch.StartNew();
                        long written;
                        string sha = ImageJob.Write(dev, image, (done, total) => Progress(s, "Gravando", done, total, t0), ct, out written);
                        if (written < fileLen)
                            Log(string.Format("{0}: a imagem ({1}) é maior que o cartão; o excedente só tem zeros e foi descartado, como no Win32 Disk Imager.", tag, Fmt.Bytes(fileLen)));
                        Log(string.Format("{0}: gravado {1} ({2}) em {3}. SHA-256{4} {5}", tag, name, Fmt.Bytes(written), Elapsed(t0.Elapsed), written < fileLen ? " (trecho gravado)" : "", sha));
                        if (o.Verify)
                        {
                            s.Stage = "na verificação";
                            var t1 = Stopwatch.StartNew();
                            string devSha;
                            string err = ImageJob.Verify(dev, image, written, (done, total) => Progress(s, "Verificando", done, total, t1), ct, out devSha);
                            if (err != null) throw new IOException("Verificação falhou: " + err);
                            if (devSha != sha) throw new IOException("Verificação falhou: SHA-256 diferente.");
                            Log(string.Format("{0}: verificação OK em {1} (SHA-256 do cartão = arquivo).", tag, Elapsed(t1.Elapsed)));
                        }
                    }
                }
                s.Percent = 1000;
                s.StatusText = "Concluído em " + Elapsed(sw.Elapsed) + (o.Verify ? " · verificado" : "");
                s.RunState = 2;
            }
            catch (OperationCanceledException)
            {
                s.StatusText = "Cancelado — cartão incompleto";
                s.RunState = 3;
                Log(tag + ": cancelado. O cartão ficou incompleto e deve ser gravado de novo.");
            }
            catch (Exception ex)
            {
                var e = ErrorClass.Classify(ex.Message);
                s.LastError = e; s.LastErrorMessage = ex.Message; s.LastErrorTime = DateTime.Now; s.UsbEvent = 0;
                s.StatusText = ErrorStatus(s);
                s.RunState = 3;
                Log(string.Format("{0}: ERRO {1} [{2}] – {3} → {4}", tag, s.Stage, e.Title, ex.Message, e.Action));
            }
        }

        private static void Progress(Slot s, string what, long done, long total, Stopwatch t)
        {
            s.Percent = (int)(done * 1000 / Math.Max(1, total));
            double secs = Math.Max(0.001, t.Elapsed.TotalSeconds);
            double rate = done / secs;
            string eta = rate > 0 ? Elapsed(TimeSpan.FromSeconds((total - done) / rate)) : "";
            s.StatusText = string.Format("{0}  {1}%   ·   {2:0.0} MB/s   ·   faltam {3}", what, done * 100 / Math.Max(1, total), rate / 1048576.0, eta);
        }

        private static string Elapsed(TimeSpan t)
        {
            return t.TotalHours >= 1 ? string.Format("{0}h{1:00}min", (int)t.TotalHours, t.Minutes)
                 : t.TotalMinutes >= 1 ? string.Format("{0}min{1:00}s", (int)t.TotalMinutes, t.Seconds)
                 : string.Format("{0}s", Math.Max(0, (int)Math.Ceiling(t.TotalSeconds)));
        }

        // ================================================================== Leitura do cartão para .img
        private void StartRead(Slot s)
        {
            var disk = s.Current;
            if (disk == null || !disk.MediaPresent || IsBusy(s)) return;
            long partEnd;
            string partText;
            try
            {
                using (var dev = _provider.OpenForRead(disk)) partEnd = ImageReader.PartitionsEnd(dev, out partText);
            }
            catch (Exception ex) { Warn(s.Name + ": não foi possível ler o cartão – " + ex.Message); return; }
            string folder = _readFolder;
            if (folder.Length == 0 || !Directory.Exists(folder))
                folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Imagens lidas");
            string file = SafeFileName(s.Name) + "_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".img";
            int number = disk.Number;
            using (var f = new ReadImageForm(s.Name, disk, partEnd, partText, Path.Combine(folder, file), _readSaveSha,
                       p => _provider.ProtectedDisks(new[] { p }).Contains(number)))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                // O cartão pode ter sido trocado enquanto a janela estava aberta.
                if (s.Current == null || !s.Current.MediaPresent || s.Current.MediaChangeCount != disk.MediaChangeCount || IsBusy(s))
                {
                    Warn(s.Name + ": o cartão mudou enquanto a janela estava aberta. Nada foi lido.");
                    return;
                }
                _readFolder = Path.GetDirectoryName(f.ImagePath);
                _readSaveSha = f.SaveSha;
                SaveConfig();
                string path = f.ImagePath;
                long length = f.Length;
                bool verify = f.Verify, whole = f.WholeCard, saveSha = f.SaveSha;
                s.LastWasRead = true;
                s.JobDisk = disk.Number;
                s.Phase = Phase.Running;
                s.JobChangeCount = disk.MediaChangeCount;
                s.Cts = new CancellationTokenSource();
                s.RunState = 1; s.Percent = 0; s.StatusText = "Preparando leitura…";
                RefreshSlotView(s);
                UpdateHeader();
                Log(string.Format("{0}: leitura para {1} – {2} · {3} ({4}){5}", s.Name, path, disk.DisplayName, Fmt.Bytes(length),
                    whole ? "cartão inteiro" : "até o fim das partições", verify ? " · com verificação" : ""));
                if (!_sim) Native.SetThreadExecutionState(0x80000000 | 0x00000001);
                var token = s.Cts.Token;
                Task.Factory.StartNew(() => RunRead(s, disk, path, length, verify, saveSha, token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .ContinueWith(t => { try { BeginInvoke((Action)(() => OnReadDone(s))); } catch (InvalidOperationException) { } });
            }
        }

        private static string SafeFileName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c);
            return sb.Length > 0 ? sb.ToString() : "cartao";
        }

        private void RunRead(Slot s, DiskInfo disk, string path, long length, bool verify, bool saveSha, CancellationToken ct)
        {
            string tag = s.Name + " (disco " + disk.Number + ")";
            var sw = Stopwatch.StartNew();
            bool fileDone = false;
            try
            {
                using (var dev = _provider.OpenForRead(disk))
                {
                    var t0 = Stopwatch.StartNew();
                    string sha = ImageReader.Read(dev, length, path, (done, total) => Progress(s, "Lendo", done, total, t0), ct);
                    fileDone = true;
                    // O .sha256 é opcional; sem ele, um .sha256 antigo com o mesmo nome (de uma imagem substituída) é apagado
                    // para não ficar um valor que não confere com a imagem nova.
                    if (saveSha) File.WriteAllText(path + ".sha256", ImageReader.Sha256FileText(sha, path), new UTF8Encoding(false));
                    else TryDelete(path + ".sha256");
                    Log(string.Format("{0}: lido {1} ({2}) em {3}. SHA-256 {4}", tag, Path.GetFileName(path), Fmt.Bytes(length), Elapsed(t0.Elapsed), sha));
                    if (verify)
                    {
                        var t1 = Stopwatch.StartNew();
                        string devSha;
                        string err = ImageJob.Verify(dev, path, length, (done, total) => Progress(s, "Verificando", done, total, t1), ct, out devSha);
                        if (err == null && devSha != sha) err = "SHA-256 diferente";
                        if (err != null)
                        {
                            // O arquivo não confere com o cartão: não deixa uma imagem duvidosa para trás.
                            TryDelete(path); TryDelete(path + ".sha256");
                            throw new IOException("verificação falhou (" + err + "); o arquivo foi apagado. Leia de novo (se repetir, troque o leitor ou o cartão)");
                        }
                        Log(string.Format("{0}: verificação OK em {1} (cartão relido = arquivo).", tag, Elapsed(t1.Elapsed)));
                    }
                }
                s.Percent = 1000;
                s.StatusText = "Imagem lida em " + Elapsed(sw.Elapsed) + (verify ? " · verificada" : "") + " · " + Path.GetFileName(path);
                s.RunState = 2;
            }
            catch (OperationCanceledException)
            {
                if (fileDone)
                {
                    s.StatusText = "Imagem lida, mas a verificação foi cancelada · " + Path.GetFileName(path);
                    Log(tag + ": verificação cancelada. A imagem " + Path.GetFileName(path) + " foi lida inteira, mas não foi conferida com o cartão.");
                }
                else
                {
                    s.StatusText = "Leitura cancelada — nenhum arquivo foi criado";
                    Log(tag + ": leitura cancelada; o arquivo incompleto foi apagado.");
                }
                s.RunState = 3;
            }
            catch (Exception ex)
            {
                var e = ErrorClass.Classify(ex.Message);
                s.StatusText = "Erro na leitura: " + e.Title + " · " + e.Short;
                s.RunState = 3;
                Log(string.Format("{0}: ERRO na leitura [{1}] – {2} → {3}", tag, e.Title, ex.Message, e.Action));
            }
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        private void OnReadDone(Slot s)
        {
            // O cartão não foi alterado: o slot fica com o resultado à vista e o botão "Iniciar" disponível.
            s.Phase = Phase.Done;
            s.JobDisk = -1;
            s.DoneOk = s.RunState == 2;
            s.DoneChangeCount = s.JobChangeCount;
            if (_slots.All(x => x.Phase != Phase.Running) && !_sim) Native.SetThreadExecutionState(0x80000000);
            if (s.DoneOk) SystemSounds.Asterisk.Play(); else SystemSounds.Hand.Play();
            RefreshSlotView(s);
            UpdateHeader();
            _pollNow.Set();
        }

        // ================================================================== Recuperação de arquivos
        private void OpenRecovery()
        {
            if (_bench)
            {
                if (ModernDialog.Show(this, "Recuperar arquivos",
                        "O modo bancada será desativado: com ele ativo, um cartão inserido para recuperação seria apagado e gravado automaticamente.",
                        new[] { "Desativar e continuar", "Cancelar" }, 0, Theme.Warning, "") != 0) return;
                _tBench.Checked = false;
            }
            Log("Recuperação de arquivos aberta.");
            using (var f = new RecoveryForm(_provider, _protPaths, id => _slots.Any(s => IsBusy(s) && s.ReaderId == id), msg => Log("Recuperação: " + msg)))
                f.ShowDialog(this);
        }

        // ================================================================== Modo bancada
        private void OnBenchToggled()
        {
            if (_suppressBenchEvent) return;
            if (_tBench.Checked)
            {
                var bound = _slots.Where(s => s.Current != null).OrderBy(s => s.Number).ToList();
                if (bound.Count == 0) { SetBench(false); Warn("Conecte ao menos um leitor de cartão antes de ativar o modo bancada."); return; }
                var o = CurrentOptions();
                var sb = new StringBuilder();
                sb.AppendLine("Com o modo bancada ativo, cada cartão inserido num destes leitores é APAGADO e gravado automaticamente após a contagem (dá para cancelar no slot durante ela):");
                sb.AppendLine();
                foreach (var s in bound.Take(20))
                    sb.AppendLine(bound.Count <= 8
                        ? s.Name + ":  " + s.ReaderLabel + (o.Write ? "\n            → " + (s.ImagePath.Length > 0 ? Path.GetFileName(s.ImagePath) : "(sem imagem)") : "")
                        : s.Name + "  ·  " + s.ReaderLabel + (o.Write ? "  →  " + (s.ImagePath.Length > 0 ? Path.GetFileName(s.ImagePath) : "(sem imagem)") : ""));
                if (bound.Count > 20) sb.AppendLine("… e mais " + (bound.Count - 20) + " slot(s)");
                sb.AppendLine();
                sb.AppendLine("Etapas: " + StepsText(o));
                sb.AppendLine();
                sb.AppendLine("Também vale para leitores e pendrives conectados depois, em qualquer porta (inclusive portas novas). Cartões que já estão nos leitores agora não são gravados sozinhos. Só grava sozinho dispositivo de até 128 GB; maior que isso, só clicando em Iniciar.");
                sb.AppendLine();
                sb.Append("Escolha o tempo da contagem antes de gravar cada cartão:");
                var buttons = CountdownChoices.Select(c => "Ativar · " + c + " s").Concat(new[] { "Cancelar" }).ToArray();
                int primary = Math.Max(0, Array.IndexOf(CountdownChoices, _countdownSeconds));
                int choice = ModernDialog.Show(this, "Ativar modo bancada", sb.ToString(), buttons, primary, Theme.Warning, "");
                if (choice < 0 || choice >= CountdownChoices.Length) { SetBench(false); return; }
                _countdownSeconds = CountdownChoices[choice];
                SaveConfig();
                _bench = true;
                foreach (var s in _slots) if (s.Phase == Phase.Ready) s.Fresh = false;
                Log("Modo bancada ATIVADO (contagem de " + _countdownSeconds + " s). " + StepsText(o) + ".");
            }
            else
            {
                _bench = false;
                foreach (var s in _slots) if (s.Phase == Phase.Countdown) { s.Phase = Phase.Ready; s.Fresh = false; }
                foreach (var s in _slots) { s.ErrorHold = false; s.HoldReason = ""; }
                Log("Modo bancada desativado.");
            }
            foreach (var s in _slots) RefreshSlotView(s);
            UpdateHeader();
        }

        private void SetBench(bool on)
        {
            _suppressBenchEvent = true;
            _tBench.Checked = on;
            _suppressBenchEvent = false;
            _bench = on;
            UpdateHeader();
        }

        // ================================================================== Registro e configuração
        private void Log(string msg)
        {
            string line = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + "   " + msg;
            lock (_logLock)
            {
                _pendingLog.Enqueue(line);
                try
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(Path.Combine(LogDir, DateTime.Now.ToString("yyyy-MM-dd") + (_sim ? "_sim" : "") + ".txt"), line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }

        private void Warn(string msg) { ModernDialog.Warn(this, "Atenção", msg); }

        private string ConfigPath { get { return _sim ? Path.Combine(DataDir, "config_sim.txt") : ConfigFile; } }

        private void LoadConfig()
        {
            var saved = new SortedDictionary<int, Dictionary<string, string>>();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    foreach (var line in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                        if (k == "imagem") SetDefaultImage(v);
                        else if (k == "rotulo") _label.Box.Text = v;
                        else if (k == "formatar") _tFormat.Checked = v == "1";
                        else if (k == "apagartudo") _tWipe.Checked = v == "1";
                        else if (k == "gravar") _tWrite.Checked = v == "1";
                        else if (k == "verificar") _tVerify.Checked = v == "1";
                        else if (k == "pastaleitura") _readFolder = v;
                        else if (k == "leiturasha256") _readSaveSha = v == "1";
                        else if (k == "contagembancada") { int cs; if (int.TryParse(v, out cs) && Array.IndexOf(CountdownChoices, cs) >= 0) _countdownSeconds = cs; }
                        else if (k == "contador")
                        {
                            var p = v.Split(';');
                            if (p.Length == 3 && p[0] == DateTime.Now.ToString("yyyy-MM-dd")) { _counterDate = p[0]; int.TryParse(p[1], out _okToday); int.TryParse(p[2], out _failToday); }
                        }
                        else
                        {
                            var mm = SlotKey.Match(k);
                            if (!mm.Success) continue;
                            int n = int.Parse(mm.Groups[1].Value);
                            string sub = mm.Groups[2].Success ? mm.Groups[2].Value : "imagem";
                            Dictionary<string, string> d;
                            if (!saved.TryGetValue(n, out d)) saved[n] = d = new Dictionary<string, string>();
                            d[sub] = v;
                        }
                    }
                }
            }
            catch { }
            // Slots salvos: um por porta conhecida (formatos antigos de porta são ignorados).
            foreach (var kv in saved)
            {
                string port;
                if (kv.Key < 1 || kv.Key > 999 || !kv.Value.TryGetValue("porta", out port) || port.Length == 0 || port.StartsWith("PORTA|") || port.StartsWith("PORTA2|")) continue;
                if (_slots.Any(x => x.ReaderId == port || x.Number == kv.Key)) continue;
                var s = CreateSlot(kv.Key, port);
                string v;
                if (kv.Value.TryGetValue("nome", out v) && v.Trim().Length > 0) s.Name = v.Trim();
                if (kv.Value.TryGetValue("leitornome", out v)) s.ReaderLabel = v;
                if (kv.Value.TryGetValue("imagem", out v)) SetSlotImage(s, v);
            }
            UpdateEnabled();
        }

        private static readonly System.Text.RegularExpressions.Regex SlotKey = new System.Text.RegularExpressions.Regex(@"^slot(\d{1,3})(?:\.(\w+))?$");

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var lines = new List<string>
                {
                    "imagem=" + _defaultImagePath, "rotulo=" + _label.Box.Text,
                    "formatar=" + (_tFormat.Checked ? "1" : "0"), "apagartudo=" + (_tWipe.Checked ? "1" : "0"), "gravar=" + (_tWrite.Checked ? "1" : "0"), "verificar=" + (_tVerify.Checked ? "1" : "0"),
                    "contador=" + _counterDate + ";" + _okToday + ";" + _failToday,
                    "pastaleitura=" + _readFolder,
                    "leiturasha256=" + (_readSaveSha ? "1" : "0"),
                    "contagembancada=" + _countdownSeconds
                };
                foreach (var x in _slots.OrderBy(x => x.Number))
                {
                    string k = "slot" + x.Number;
                    lines.Add(k + "=" + x.ImagePath);
                    lines.Add(k + ".nome=" + x.Name);
                    lines.Add(k + ".porta=" + x.ReaderId);
                    lines.Add(k + ".leitornome=" + x.ReaderLabel);
                }
                File.WriteAllLines(ConfigPath, lines, new UTF8Encoding(false));
            }
            catch { }
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (_slots.Any(s => s.Phase == Phase.Running))
            {
                e.Cancel = true;
                if (ModernDialog.Show(this, "Trabalho em andamento", "Fechar agora cancela os trabalhos em andamento: cartões em gravação ficam incompletos e leituras para .img não geram arquivo.\n\nCancelar e fechar?",
                        new[] { "Cancelar e fechar", "Continuar" }, 0, Theme.Danger, "") != 0) return;
                SetBench(false);
                CancelAll();
                var t = new System.Windows.Forms.Timer { Interval = 300 };
                t.Tick += (s, a) => { if (_slots.All(x => x.Phase != Phase.Running)) { t.Stop(); Close(); } };
                t.Start();
                return;
            }
            _closing = true;
            _pollNow.Set();
            SaveConfig();
        }
    }
}
