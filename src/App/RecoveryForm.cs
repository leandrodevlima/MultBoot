using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GravadorSD.Core;
using GravadorSD.Core.Recovery;

namespace GravadorSD.App
{
    /// <summary>
    /// Recuperação de arquivos de um cartão: apagados (pelo sistema de arquivos FAT/exFAT) ou por varredura
    /// completa (cartão formatado ou corrompido). O cartão é apenas lido; os arquivos vão para outra unidade.
    /// </summary>
    public sealed class RecoveryForm : Form
    {
        private const string GlyphSearch = "\uE721", GlyphScan = "\uE773", GlyphRecover = "\uE81C";

        private readonly IDiskProvider _provider;
        private readonly string[] _protPaths;
        private readonly Func<string, bool> _readerBusy;
        private readonly Action<string> _log;
        private List<DiskInfo> _disks = new List<DiskInfo>();
        private DiskInfo _selected;

        private readonly Picker _disk;
        private readonly FlatButton _health;
        private readonly FlatButton _refresh, _btnDeleted, _btnCarve, _btnStop, _btnAll, _btnNone, _btnGood, _btnDest, _btnSave;
        private readonly Toggle _tText, _tMedia, _tDocs, _tArchives, _tOthers, _tExisting;
        private readonly Label _status, _summary;
        private readonly ToolTip _statusTip = new ToolTip { AutoPopDelay = 30000 };
        private readonly ProgressLine _progress;
        private readonly ListView _list;
        private readonly TextField _dest;

        private CancellationTokenSource _cts;
        private DiskInfo _scannedDisk;
        private bool _savedSinceScan, _healthOpen;
        private HashSet<string> _seenKeys;
        private bool _busy;
        private bool _closeWhenIdle;
        private int _sortColumn = -1;
        private bool _sortAsc = true;

        public RecoveryForm(IDiskProvider provider, string[] protPaths, Func<string, bool> readerBusy, Action<string> log)
        {
            _provider = provider;
            _protPaths = protPaths;
            _readerBusy = readerBusy ?? (id => false);
            _log = log;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Recuperar arquivos";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            ClientSize = new Size(1120, 760);
            MinimumSize = new Size(940, 600);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = true;
            ShowInTaskbar = true;   // minimizada, a janela fica na barra de tarefas para voltar
            Theme.ApplyIcon(this);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(22, 16, 22, 18), BackColor = Theme.Bg };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 86));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 66));   // 2 linhas de situação (o resumo com avisos é longo)
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 124));
            Controls.Add(root);

            // Cabeçalho
            var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0) };
            head.Controls.Add(new Label { Text = "Recuperar arquivos", Font = Theme.F(15f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(0, 0), BackColor = Theme.Bg });
            head.Controls.Add(new Label
            {
                Text = "O cartão é apenas lido; nada é gravado nele. Os arquivos recuperados são salvos em outra unidade (ex.: o disco do computador).\r\n"
                     + "Quanto menos o cartão for usado depois da perda, maiores as chances: não grave nada nele antes de recuperar.",
                Font = Theme.F(9.25f), ForeColor = Theme.Dim, AutoSize = true, Location = new Point(2, 30), BackColor = Theme.Bg
            });
            root.Controls.Add(head, 0, 0);

            // Escolha do cartão
            var cardSel = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(14, 12, 14, 12) };
            var selRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Surface, Margin = new Padding(0) };
            selRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            selRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            selRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            selRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // o campo ocupa exatamente a altura do cartão (sem cortar)
            _disk = new Picker { Dock = DockStyle.Fill, Glyph = Glyphs.Sd, Placeholder = "Procurando cartões…", Margin = new Padding(0, 0, 12, 0) };
            _disk.Click += (s, e) => ShowDiskMenu();
            _refresh = new FlatButton("Atualizar", ButtonKind.Secondary, Glyphs.Refresh) { Height = 44, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0) };
            _refresh.Click += async (s, e) => await LoadDisks();
            selRow.Controls.Add(_disk, 0, 0);
            selRow.Controls.Add(_refresh, 1, 0);
            _health = new FlatButton("Verificar saúde", ButtonKind.Secondary, Glyphs.Check) { Height = 44, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(10, 0, 0, 0) };
            _health.Click += (s, e) => OpenHealth();
            selRow.Controls.Add(_health, 2, 0);
            cardSel.Controls.Add(selRow);
            root.Controls.Add(cardSel, 0, 1);
            // Garantia para qualquer escala de tela: depois do ajuste automático de DPI, a linha do cartão
            // precisa caber o campo (2 linhas de texto) mais as margens do cartão, já em pixels reais.
            Shown += (s, e) => DiskWatch.Changed += OnDisks;
            FormClosed += (s, e) => DiskWatch.Changed -= OnDisks;
            Load += (s, e) =>
            {
                int need = (int)Math.Ceiling(50 * Theme.Scale(this)) + cardSel.Padding.Vertical + cardSel.Margin.Vertical;
                if (root.RowStyles[1].Height < need) root.RowStyles[1].Height = need;
            };

            // Modo e tipos
            var cardMode = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(14, 10, 14, 10) };
            var modeGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Surface, Margin = new Padding(0) };
            modeGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            modeGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var modeRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0) };
            _btnDeleted = new FlatButton("Procurar apagados", ButtonKind.Primary, GlyphSearch) { Height = 44, Margin = new Padding(0, 0, 10, 0) };
            _btnCarve = new FlatButton("Varredura completa", ButtonKind.Secondary, GlyphScan) { Height = 44, Margin = new Padding(0, 0, 10, 0) };
            _btnStop = new FlatButton("Parar", ButtonKind.Danger, Glyphs.Stop) { Height = 44, Enabled = false, Margin = new Padding(0, 0, 18, 0) };
            _tExisting = new Toggle("Listar também os arquivos existentes", false) { Margin = new Padding(0, 6, 0, 0) };
            _btnDeleted.Click += async (s, e) => await RunDeleted();
            _btnCarve.Click += async (s, e) => await RunCarve();
            _btnStop.Click += (s, e) => { if (_cts != null) _cts.Cancel(); };
            modeRow.Controls.AddRange(new Control[] { _btnDeleted, _btnCarve, _btnStop, _tExisting });
            var typeRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, BackColor = Theme.Surface, Margin = new Padding(0, 4, 0, 0) };
            typeRow.Controls.Add(new Label { Text = "Tipos:", ForeColor = Theme.Dim, AutoSize = true, Margin = new Padding(0, 8, 12, 0), BackColor = Theme.Surface });
            _tText = new Toggle("Logs e textos", true);
            _tMedia = new Toggle("Fotos e vídeos", true);
            _tDocs = new Toggle("Documentos", true);
            _tArchives = new Toggle("Compactados", true);
            _tOthers = new Toggle("Outros (só em apagados)", true);
            foreach (var t in new[] { _tText, _tMedia, _tDocs, _tArchives, _tOthers }) t.Margin = new Padding(0, 0, 18, 0);
            typeRow.Controls.AddRange(new Control[] { _tText, _tMedia, _tDocs, _tArchives, _tOthers });
            modeGrid.Controls.Add(modeRow, 0, 0);
            modeGrid.Controls.Add(typeRow, 0, 1);
            cardMode.Controls.Add(modeGrid);
            root.Controls.Add(cardMode, 0, 2);

            // Situação
            var statusGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg, Margin = new Padding(0) };
            statusGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            statusGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _status = new Label { Dock = DockStyle.Fill, Font = Theme.F(10f, FontStyle.Bold), ForeColor = Theme.Dim, TextAlign = ContentAlignment.MiddleLeft, BackColor = Theme.Bg, AutoEllipsis = true,
                                  Text = "Escolha o cartão e o tipo de busca." };
            // Texto inteiro ao passar o mouse, se ainda assim não couber em 2 linhas.
            _status.TextChanged += (s, e) => _statusTip.SetToolTip(_status, _status.Text.Length > 120 ? _status.Text : null);
            _progress = new ProgressLine { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 10) };
            statusGrid.Controls.Add(_status, 0, 0);
            statusGrid.Controls.Add(_progress, 0, 1);
            root.Controls.Add(statusGrid, 0, 3);

            // Lista
            var listCard = new Card { Dock = DockStyle.Fill, Fill = Theme.LogBg, BackColor = Theme.LogBg, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(6) };
            _list = new ListView
            {
                Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false,
                BorderStyle = BorderStyle.None, BackColor = Theme.LogBg, ForeColor = Theme.Text, Font = Theme.F(9.25f), OwnerDraw = true
            };
            _list.Columns.Add("Nome", 260);
            _list.Columns.Add("Pasta / origem", 210);
            _list.Columns.Add("Tipo", 60);
            _list.Columns.Add("Tamanho", 90, HorizontalAlignment.Right);
            _list.Columns.Add("Modificado", 130);
            _list.Columns.Add("Situação", 200);
            _list.Columns.Add("Observação", 300);
            _list.DrawColumnHeader += DrawHeader;
            _list.DrawItem += (s, e) => e.DrawDefault = true;
            _list.DrawSubItem += (s, e) => e.DrawDefault = true;
            _list.ColumnClick += (s, e) => SortBy(e.Column);
            _list.ItemChecked += (s, e) => { if (!_bulk) UpdateSummary(); };
            listCard.Controls.Add(_list);
            root.Controls.Add(listCard, 0, 4);

            // Rodapé: seleção, destino e recuperar
            var foot = new Card { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(14, 10, 14, 10) };
            var footGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = Theme.Surface, Margin = new Padding(0) };
            footGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            footGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var selBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Theme.Surface, Margin = new Padding(0) };
            _btnAll = new FlatButton("Marcar todos", ButtonKind.Secondary) { Margin = new Padding(0, 0, 8, 0) };
            _btnGood = new FlatButton("Marcar só os bons", ButtonKind.Secondary) { Margin = new Padding(0, 0, 8, 0) };
            _btnNone = new FlatButton("Desmarcar", ButtonKind.Secondary) { Margin = new Padding(0, 0, 18, 0) };
            _btnAll.Click += (s, e) => CheckWhere(it => true);
            _btnGood.Click += (s, e) => CheckWhere(Confirmed);
            _btnNone.Click += (s, e) => CheckWhere(it => false);
            _summary = new Label { AutoSize = true, ForeColor = Theme.Dim, Margin = new Padding(0, 9, 0, 0), BackColor = Theme.Surface, Text = "" };
            selBar.Controls.AddRange(new Control[] { _btnAll, _btnGood, _btnNone, _summary });
            var destRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, BackColor = Theme.Surface, Margin = new Padding(0, 6, 0, 0) };
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            destRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _dest = new TextField(300) { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 10, 0) };
            _dest.Box.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Arquivos recuperados do cartão");
            _btnDest = new FlatButton("Escolher pasta", ButtonKind.Secondary, Glyphs.Folder) { Height = 42, Margin = new Padding(0, 1, 8, 0) };
            _btnDest.Click += (s, e) => ChooseDest();
            _btnSave = new FlatButton("Recuperar marcados", ButtonKind.Primary, GlyphRecover, 10.5f) { Height = 42, Enabled = false, Margin = new Padding(0, 1, 0, 0) };
            _btnSave.Click += async (s, e) => await SaveChecked();
            destRow.Controls.Add(new Label { Text = "Salvar em", ForeColor = Theme.Dim, AutoSize = true, Margin = new Padding(0, 13, 10, 0), BackColor = Theme.Surface }, 0, 0);
            destRow.Controls.Add(_dest, 1, 0);
            destRow.Controls.Add(_btnDest, 2, 0);
            destRow.Controls.Add(_btnSave, 3, 0);
            footGrid.Controls.Add(selBar, 0, 0);
            footGrid.Controls.Add(destRow, 0, 1);
            foot.Controls.Add(footGrid);
            root.Controls.Add(foot, 0, 5);

            ResumeLayout(true);
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
            UpdateButtons();
        }

        private bool _bulk;

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            await LoadDisks();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy)
            {
                // Termina com segurança: cancela e fecha quando a tarefa parar.
                e.Cancel = true;
                _closeWhenIdle = true;
                if (_cts != null) _cts.Cancel();
                _status.Text = "Parando…";
                return;
            }
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------------ cartões
        private async Task LoadDisks()
        {
            if (_busy) return;
            _refresh.Enabled = false;
            try
            {
                var found = await Task.Run(() =>
                {
                    var all = _provider.Enumerate();
                    var prot = _provider.ProtectedDisks(_protPaths);
                    return all.Where(d => d.MediaPresent && !prot.Contains(d.Number)).ToList();
                });
                _disks = found.Where(d => !_readerBusy(d.ReaderId)).ToList();
                int busy = found.Count - _disks.Count;
                if (_selected != null) _selected = _disks.FirstOrDefault(d => d.ReaderId == _selected.ReaderId && d.Size == _selected.Size);
                if (_selected == null && _disks.Count > 0) _selected = _disks[0];
                ShowSelected(busy);
            }
            catch (Exception ex)
            {
                _disks = new List<DiskInfo>();
                _selected = null;
                _disk.Placeholder = "Falha ao listar os cartões: " + ex.Message;
                _disk.Set("", "", true);
            }
            finally
            {
                _refresh.Enabled = true;
                UpdateButtons();
            }
        }

        private static string DiskKey(DiskInfo d) { return d.ReaderId + "|" + d.Size + "|" + d.Serial + "|" + d.Model + "|" + d.MediaChangeCount; }

        /// <summary>
        /// Listagem nova do programa principal. Parada (sem busca nem cópia rodando): a lista de cartões se atualiza
        /// sozinha e um cartão/pendrive recém-colocado passa a ser o escolhido — a não ser que haja arquivos encontrados
        /// e ainda não salvos de um cartão que continua conectado (para não descartar o resultado sem querer).
        /// </summary>
        private void OnDisks(List<DiskInfo> readers)
        {
            if (_busy || _healthOpen || IsDisposed) return;
            var avail = readers.Where(d => d.MediaPresent && !_readerBusy(d.ReaderId)).ToList();
            int busy = readers.Count(d => d.MediaPresent) - avail.Count;
            var keys = new HashSet<string>(avail.Select(DiskKey));
            var prev = _seenKeys;
            _seenKeys = keys;
            if (prev == null || prev.SetEquals(keys)) return;
            // Discos protegidos (Windows, programa, imagens) nunca aparecem; a listagem do programa principal já os tirou.
            _disks = avail;
            bool pendingResults = _list.Items.Count > 0 && _scannedDisk != null && !_savedSinceScan;
            var fresh = avail.FirstOrDefault(d => !prev.Contains(DiskKey(d)));
            var stillSelected = _selected == null ? null : avail.FirstOrDefault(d => DiskKey(d) == DiskKey(_selected))
                                ?? avail.FirstOrDefault(d => d.ReaderId == _selected.ReaderId && d.Size == _selected.Size && d.Serial == _selected.Serial && d.MediaChangeCount == _selected.MediaChangeCount);
            if (pendingResults)
            {
                // Mantém a escolha; só atualiza a lista.
                if (stillSelected != null) _selected = stillSelected;
                ShowSelected(busy);
                UpdateButtons();
                return;
            }
            var target = fresh ?? stillSelected ?? avail.FirstOrDefault();
            if (target == null)
            {
                _selected = null;
                ShowSelected(busy);
                UpdateButtons();
                return;
            }
            SelectDisk(target);
            if (fresh != null && fresh == target)
            {
                _status.ForeColor = Theme.Dim;
                _status.Text = "Cartão escolhido: " + target.DisplayName + " · " + Fmt.Bytes(target.Size) + ". Escolha o tipo de busca.";
            }
        }

        private void ShowSelected(int busy)
        {
            if (_selected == null)
            {
                _disk.Placeholder = busy > 0 ? "Nenhum cartão livre (os cartões em gravação não podem ser lidos agora)" : "Nenhum cartão encontrado — insira o cartão ou pendrive (a lista se atualiza sozinha)";
                _disk.Set("", "", true);
            }
            else _disk.Set(_selected.DisplayName, _selected.CardText + (_selected.Location.Length > 0 ? " · " + _selected.Location : ""), false);
        }

        private void ShowDiskMenu()
        {
            if (_busy || _disks.Count == 0) return;
            var m = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Theme.F(9.5f), ShowCheckMargin = true, ShowImageMargin = false };
            foreach (var d in _disks)
            {
                var disk = d;
                var it = new ToolStripMenuItem(disk.ToString()) { Checked = _selected != null && _selected.ReaderId == disk.ReaderId };
                it.Click += (a, b) => SelectDisk(disk);
                m.Items.Add(it);
            }
            m.Show(_disk, new Point(0, _disk.Height + 2));
        }

        private void SelectDisk(DiskInfo disk)
        {
            bool changed = _selected == null || _selected.ReaderId != disk.ReaderId;
            _selected = disk;
            ShowSelected(0);
            if (changed && _scannedDisk != null)
            {
                _list.Items.Clear();
                _scannedDisk = null;
                _progress.Value = 0;
                _status.ForeColor = Theme.Dim;
                _status.Text = "Escolha o tipo de busca.";
                UpdateSummary();
            }
            UpdateButtons();
        }

        private CarveGroups SelectedGroups()
        {
            var g = CarveGroups.None;
            if (_tText.Checked) g |= CarveGroups.Textos;
            if (_tMedia.Checked) g |= CarveGroups.FotosVideos;
            if (_tDocs.Checked) g |= CarveGroups.Documentos;
            if (_tArchives.Checked) g |= CarveGroups.Compactados;
            return g;
        }

        // ------------------------------------------------------------------ buscas
        private async Task RunDeleted()
        {
            var d = _selected;
            if (d == null || _busy) return;
            var groups = SelectedGroups();
            bool others = _tOthers.Checked, existing = _tExisting.Checked;
            if (groups == CarveGroups.None && !others) { ModernDialog.Warn(this, "Nenhum tipo escolhido", "Ligue ao menos um tipo de arquivo."); return; }
            await RunScan(d, "Procurando arquivos apagados…", token =>
            {
                using (var dev = OpenResilient(d, token))
                {
                    var r = new DeviceReader(dev);
                    var res = RecoveryEngine.FindInFileSystem(r, existing, groups, others, msg => SetStatus(msg, -1), token);
                    string vols = res.Volumes.Count == 0 ? "Nenhum sistema de arquivos FAT/exFAT encontrado. Use a Varredura completa."
                                                         : string.Join(" · ", res.Volumes);
                    if (dev.HasProblems || dev.Reconnects > 0) vols += " · Atenção: " + dev.Summary();
                    return Tuple.Create(res.Items, vols);
                }
            });
        }

        private async Task RunCarve()
        {
            var d = _selected;
            if (d == null || _busy) return;
            var groups = SelectedGroups();
            if (groups == CarveGroups.None) { ModernDialog.Warn(this, "Nenhum tipo escolhido", "Ligue ao menos um dos quatro grupos de arquivos (Outros não se aplica à varredura)."); return; }
            var found = new List<RecoveredItem>();
            await RunScan(d, "Varredura completa do cartão…", token =>
            {
                using (var dev = OpenResilient(d, token))
                {
                    var r = new DeviceReader(dev);
                    var sw = Stopwatch.StartNew();
                    var items = found;
                    new Carver(r, groups, token).Scan(items, (pos, total) =>
                    {
                        double f = total > 0 ? (double)pos / total : 0;
                        string eta = "";
                        if (f > 0.01 && f < 1) eta = " · faltam " + Eta(TimeSpan.FromSeconds(sw.Elapsed.TotalSeconds * (1 - f) / f));
                        SetStatus(string.Format("Varredura: {0} de {1} ({2:0}%){3}", Fmt.Bytes(pos), Fmt.Bytes(total), f * 100, eta), f);
                    });
                    string note = items.Count >= Carver.MaxItems ? "Limite de " + Carver.MaxItems + " arquivos atingido; a varredura parou antes do fim." : "Varredura de " + Fmt.Bytes(r.Length) + " concluída em " + Eta(sw.Elapsed) + ".";
                    if (dev.HasProblems || dev.Reconnects > 0) note += " Atenção: " + dev.Summary() + " Arquivos que passam por esses trechos saem como PARCIAL.";
                    return Tuple.Create(items, note);
                }
            }, found);
        }

        /// <summary>Abre a verificação de saúde do cartão escolhido (a recuperação fica parada enquanto isso).</summary>
        private void OpenHealth()
        {
            var d = _selected;
            if (d == null || _busy) return;
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GravadorSDMulti");
            bool pending = _list.Items.Count > 0 && _scannedDisk != null && _scannedDisk.ReaderId == d.ReaderId && !_savedSinceScan;
            _healthOpen = true;
            try
            {
                using (var f = new HealthForm(_provider, d, _protPaths, _log, Path.Combine(data, "logs"), Path.Combine(data, "saude"), pending, _readerBusy))
                    f.ShowDialog(this);
            }
            finally
            {
                _healthOpen = false;
                _seenKeys = null;     // o teste pode ter retirado/recolocado o dispositivo: a próxima listagem só sincroniza
            }
            var _ = LoadDisks();
        }

        /// <summary>
        /// Abre o cartão com leitura tolerante a defeitos: trecho ilegível vira zeros e não interrompe a busca; se o
        /// cartão desconectar, espera ele voltar (o Windows pode trocar o número do disco) e reabre pela mesma porta.
        /// </summary>
        private ResilientDevice OpenResilient(DiskInfo d, CancellationToken ct)
        {
            return new ResilientDevice(_provider.OpenForRead(d), () =>
            {
                var cur = _provider.Enumerate().FirstOrDefault(x => x.ReaderId == d.ReaderId && x.MediaPresent && x.Size == d.Size
                                                                   && x.Model == d.Model && x.Serial == d.Serial);
                return cur == null ? null : _provider.OpenForRead(cur);
            }, ct, msg => SetStatus(msg, -1));
        }

        /// <param name="partial">Lista preenchida durante a busca; se a busca for interrompida, mostra o que já foi achado.</param>
        private async Task RunScan(DiskInfo d, string title, Func<CancellationToken, Tuple<List<RecoveredItem>, string>> work, List<RecoveredItem> partial = null)
        {
            SetBusy(true);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _status.ForeColor = Theme.Dim;
            SetStatus(title, -1);
            _list.Items.Clear();
            UpdateSummary();
            Log("Busca em " + d + ": " + title.TrimEnd('…'));
            try
            {
                var res = await Task.Run(() => work(token));
                _scannedDisk = d;
                _savedSinceScan = false;
                Fill(res.Item1);
                _status.ForeColor = res.Item1.Count > 0 && !res.Item2.Contains("Atenção:") ? Theme.Success : Theme.Warning;
                _status.Text = res.Item1.Count == 0 ? "Nenhum arquivo encontrado. " + res.Item2 : FoundSummary(res.Item1) + " " + res.Item2;
                _progress.Value = 1;
                Log(_status.Text);
            }
            catch (OperationCanceledException)
            {
                _status.ForeColor = Theme.Warning;
                if (partial != null && partial.Count > 0)
                {
                    _scannedDisk = d;
                    _savedSinceScan = false;
                    Fill(partial);
                    _status.Text = "Varredura interrompida — " + partial.Count + " arquivo(s) encontrados até o ponto em que parou.";
                }
                else _status.Text = "Busca interrompida.";
                Log(_status.Text);
            }
            catch (Exception ex)
            {
                _status.ForeColor = Theme.Danger;
                _status.Text = "Erro ao ler o cartão: " + ex.Message;
                _progress.Value = 0;
                Log("Erro: " + ex.Message);
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                SetBusy(false);
            }
        }

        private void Fill(List<RecoveredItem> items)
        {
            _bulk = true;
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                _list.ListViewItemSorter = null;
                _sortColumn = -1;
                var rows = new ListViewItem[items.Count];
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    string where = it.Origin == ItemOrigin.Varredura ? "Varredura · setor " + (it.FirstOffset / 512) : (it.Folder.Length > 0 ? it.Folder : "(raiz)");
                    if (it.Origin == ItemOrigin.Existente) where += " · existente";
                    var row = new ListViewItem(new[]
                    {
                        it.Name, where, it.Type, Fmt.Bytes(it.Size),
                        it.Modified.HasValue ? it.Modified.Value.ToString("dd/MM/yyyy HH:mm") : "", it.Status, it.Note
                    })
                    { Tag = it, Checked = Confirmed(it) && it.Origin != ItemOrigin.Existente, UseItemStyleForSubItems = true };
                    row.ForeColor = it.Origin == ItemOrigin.Existente ? Theme.Dim : it.Good ? Theme.Text : Theme.Warning;
                    rows[i] = row;
                }
                _list.Items.AddRange(rows);
            }
            finally
            {
                _list.EndUpdate();
                _bulk = false;
            }
            UpdateSummary();
        }

        // ------------------------------------------------------------------ seleção
        /// <summary>Provável: sem conferência possível (texto sem marca de fim, PDF até o último %%EOF, área sem FAT/bitmap).</summary>
        private static bool Probable(RecoveredItem it) { return it.Good && (it.Status ?? "").StartsWith("Provável", StringComparison.Ordinal); }

        /// <summary>Bom de fato: situação boa e conferida (vem marcado e entra em "Marcar só os bons").</summary>
        private static bool Confirmed(RecoveredItem it) { return it.Good && !Probable(it); }

        /// <summary>Resumo da busca separando bons, prováveis e com problema.</summary>
        private static string FoundSummary(List<RecoveredItem> items)
        {
            int good = items.Count(Confirmed), probable = items.Count(Probable), bad = items.Count - good - probable;
            var parts = new List<string>();
            parts.Add(good + (good == 1 ? " bom" : " bons"));
            if (probable > 0) parts.Add(probable + (probable == 1 ? " provável" : " prováveis") + " (vêm desmarcados)");
            if (bad > 0) parts.Add(bad + " com problema");
            return items.Count + " arquivo(s) encontrados: " + string.Join(", ", parts) + ".";
        }

        private void CheckWhere(Func<RecoveredItem, bool> pred)
        {
            _bulk = true;
            _list.BeginUpdate();
            foreach (ListViewItem row in _list.Items) row.Checked = pred((RecoveredItem)row.Tag);
            _list.EndUpdate();
            _bulk = false;
            UpdateSummary();
        }

        private List<RecoveredItem> Checked()
        {
            var l = new List<RecoveredItem>();
            foreach (ListViewItem row in _list.Items) if (row.Checked) l.Add((RecoveredItem)row.Tag);
            return l;
        }

        private void UpdateSummary()
        {
            var c = Checked();
            _summary.Text = _list.Items.Count == 0 ? "" : c.Count + " de " + _list.Items.Count + " marcados · " + Fmt.Bytes(c.Sum(i => i.Size));
            UpdateButtons();
        }

        private void SortBy(int col)
        {
            if (_sortColumn == col) _sortAsc = !_sortAsc; else { _sortColumn = col; _sortAsc = true; }
            _list.ListViewItemSorter = new RowSorter(col, _sortAsc);
            _list.Sort();
        }

        private sealed class RowSorter : IComparer
        {
            private readonly int _col; private readonly bool _asc;
            public RowSorter(int col, bool asc) { _col = col; _asc = asc; }
            public int Compare(object x, object y)
            {
                var a = (RecoveredItem)((ListViewItem)x).Tag;
                var b = (RecoveredItem)((ListViewItem)y).Tag;
                int r;
                switch (_col)
                {
                    case 3: r = a.Size.CompareTo(b.Size); break;
                    case 4: r = Nullable.Compare(a.Modified, b.Modified); break;
                    default: r = string.Compare(((ListViewItem)x).SubItems[_col].Text, ((ListViewItem)y).SubItems[_col].Text, StringComparison.CurrentCultureIgnoreCase); break;
                }
                if (r == 0) r = a.FirstOffset.CompareTo(b.FirstOffset);
                return _asc ? r : -r;
            }
        }

        // ------------------------------------------------------------------ salvar
        private void ChooseDest()
        {
            using (var f = new FolderBrowserDialog { Description = "Pasta onde os arquivos recuperados serão salvos (precisa estar em outra unidade, não no cartão).", ShowNewFolderButton = true })
            {
                try { if (Directory.Exists(_dest.Box.Text)) f.SelectedPath = _dest.Box.Text; } catch { }
                if (f.ShowDialog(this) == DialogResult.OK) _dest.Box.Text = f.SelectedPath;
            }
        }

        private async Task SaveChecked()
        {
            if (_busy || _scannedDisk == null) return;
            var items = Checked();
            if (items.Count == 0) return;
            string root = _dest.Box.Text.Trim();
            if (root.Length == 0 || !Path.IsPathRooted(root)) { ModernDialog.Warn(this, "Pasta de destino", "Informe uma pasta completa (ex.: C:\\Recuperados)."); return; }
            var src = _scannedDisk;
            try
            {
                // Confere ANTES de criar qualquer pasta: criar a pasta no próprio cartão já gravaria nele.
                if (_provider.ProtectedDisks(new[] { root }).Contains(src.Number))
                {
                    ModernDialog.Warn(this, "Destino no próprio cartão", "A pasta escolhida fica no cartão que está sendo recuperado. Salvar nele sobrescreveria os arquivos apagados. Escolha uma pasta em outra unidade.");
                    return;
                }
                Directory.CreateDirectory(root);
                long need = items.Sum(i => i.Size);
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root)));
                if (drive.IsReady && drive.AvailableFreeSpace < need + (64L << 20))
                {
                    ModernDialog.Warn(this, "Pouco espaço", "Os arquivos marcados somam " + Fmt.Bytes(need) + " e a unidade " + drive.Name + " tem " + Fmt.Bytes(drive.AvailableFreeSpace) + " livres.");
                    return;
                }
            }
            catch (Exception ex)
            {
                ModernDialog.Warn(this, "Pasta de destino", ex.Message);
                return;
            }

            string dest = Path.Combine(root, "Recuperacao_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            string doneMsg = null;
            SetBusy(true);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _status.ForeColor = Theme.Dim;
            SetStatus("Salvando " + items.Count + " arquivo(s)…", 0);
            long total = Math.Max(1, items.Sum(i => i.Size));
            try
            {
                var outcome = await Task.Run(() =>
                {
                    using (var dev = OpenResilient(src, token))
                    {
                        var r = new DeviceReader(dev);
                        return Exporter.SaveAll(r, items, dest, (done, count, bytes) =>
                            SetStatus(string.Format("Salvando: {0} de {1} arquivo(s) · {2}", done, count, Fmt.Bytes(bytes)), (double)bytes / total), token,
                            dev.Overlaps);
                    }
                });
                _progress.Value = 1;
                _status.ForeColor = outcome.Failed == 0 && outcome.Partial == 0 ? Theme.Success : Theme.Warning;
                _status.Text = outcome.Saved + " arquivo(s) salvos completos"
                    + (outcome.Partial > 0 ? ", " + outcome.Partial + " incompleto(s) salvos com PARCIAL no nome" : "")
                    + (outcome.Failed > 0 ? ", " + outcome.Failed + " com erro" : "")
                    + " · " + Fmt.Bytes(outcome.Bytes) + " gravados"
                    + (outcome.Partial > 0 || outcome.Failed > 0 ? " (veja relatorio.csv)" : "") + ".";
                Log(_status.Text + " Destino: " + dest);
                doneMsg = _status.Text;
                _savedSinceScan = true;
            }
            catch (OperationCanceledException)
            {
                _status.ForeColor = Theme.Warning;
                _status.Text = "Cópia interrompida. Os arquivos já salvos ficaram em " + dest + ".";
            }
            catch (Exception ex)
            {
                _status.ForeColor = Theme.Danger;
                _status.Text = "Erro ao salvar: " + ex.Message;
                Log("Erro ao salvar: " + ex.Message);
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                SetBusy(false);
            }
            if (doneMsg != null && !_closeWhenIdle)
            {
                int choice = ModernDialog.Show(this, "Recuperação concluída",
                    doneMsg + "\n\nPasta: " + dest + "\n\nO relatório (relatorio.csv) lista cada arquivo com a situação e o SHA-256.\n"
                    + "Arquivos marcados como Provável ou Duvidoso podem estar incompletos: abra-os para conferir.",
                    new[] { "Abrir pasta", "Fechar" }, 0, Theme.Success, Glyphs.Check);
                if (choice == 0) { try { Process.Start("explorer.exe", dest); } catch { } }
            }
        }

        // ------------------------------------------------------------------ apoio
        private long _lastStatusTick;

        private void SetStatus(string text, double fraction)
        {
            if (InvokeRequired)
            {
                long now = Environment.TickCount;
                if (now - Interlocked.Read(ref _lastStatusTick) < 150 && fraction < 1) return;
                Interlocked.Exchange(ref _lastStatusTick, now);
                try { BeginInvoke((Action)(() => SetStatus(text, fraction))); } catch (InvalidOperationException) { }
                return;
            }
            _status.Text = text;
            if (fraction < 0) _progress.Indeterminate = true;
            else { _progress.Indeterminate = false; _progress.Value = (float)Math.Min(1, fraction); }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _progress.Running = busy;
            if (!busy && _closeWhenIdle) { BeginInvoke((Action)Close); }
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool idle = !_busy;
            bool hasDisk = _selected != null;
            _btnDeleted.Enabled = _btnCarve.Enabled = idle && hasDisk;
            _btnStop.Enabled = _busy;
            _refresh.Enabled = idle;
            _health.Enabled = idle && hasDisk;
            _disk.Enabled = idle;
            foreach (var t in new[] { _tText, _tMedia, _tDocs, _tArchives, _tOthers, _tExisting }) t.Enabled = idle;
            bool any = _list.Items.Count > 0;
            _btnAll.Enabled = _btnGood.Enabled = _btnNone.Enabled = idle && any;
            _btnDest.Enabled = idle;
            _dest.Enabled = idle;
            _btnSave.Enabled = idle && any && _list.CheckedItems.Count > 0;
            _list.Enabled = idle || !any;
        }

        private void Log(string msg)
        {
            if (_log != null) _log(msg);
        }

        private static string Eta(TimeSpan t)
        {
            return t.TotalHours >= 1 ? string.Format("{0}h{1:00}min", (int)t.TotalHours, t.Minutes)
                 : t.TotalMinutes >= 1 ? string.Format("{0}min{1:00}s", (int)t.TotalMinutes, t.Seconds)
                 : string.Format("{0}s", Math.Max(0, (int)Math.Ceiling(t.TotalSeconds)));
        }

        private void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var b = new SolidBrush(Theme.Surface)) e.Graphics.FillRectangle(b, e.Bounds);
            using (var p = new Pen(Theme.Border)) e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            string arrow = e.ColumnIndex == _sortColumn ? (_sortAsc ? "  ▲" : "  ▼") : "";
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                        (e.Header.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
            var r = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height);
            using (var f = Theme.F(8.75f, FontStyle.Bold))
                TextRenderer.DrawText(e.Graphics, e.Header.Text + arrow, f, r, Theme.Dim, flags);
        }
    }

    /// <summary>Barra de progresso fina.</summary>
    internal sealed class ProgressLine : SmoothControl
    {
        private float _value, _phase;
        private bool _indeterminate, _running;
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 40 };

        public ProgressLine()
        {
            _timer.Tick += (s, e) => { _phase = (_phase + 0.015f) % 1f; Invalidate(); };
        }

        public float Value { get { return _value; } set { _value = Math.Max(0, Math.Min(1, value)); Invalidate(); } }
        public bool Indeterminate { get { return _indeterminate; } set { _indeterminate = value; Sync(); Invalidate(); } }
        public bool Running { get { return _running; } set { _running = value; Sync(); Invalidate(); } }

        private void Sync() { _timer.Enabled = _indeterminate && _running; }

        protected override void Dispose(bool disposing) { if (disposing) _timer.Dispose(); base.Dispose(disposing); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float s = Theme.Scale(this);
            float h = Math.Min(Height, 6 * s), y = (Height - h) / 2;
            var track = new RectangleF(0, y, Width - 1, h);
            Theme.FillRound(g, Theme.Surface2, track, h / 2);
            if (_indeterminate && _running)
            {
                float w = track.Width * 0.25f;
                float x = -w + (track.Width + w) * _phase;
                var seg = RectangleF.Intersect(track, new RectangleF(x, y, w, h));
                if (seg.Width > 1) Theme.FillRound(g, Theme.Accent, seg, h / 2);
            }
            else if (_value > 0)
            {
                Theme.FillRound(g, _running ? Theme.Accent : Theme.Success, new RectangleF(0, y, Math.Max(h, track.Width * _value), h), h / 2);
            }
        }
    }
}
