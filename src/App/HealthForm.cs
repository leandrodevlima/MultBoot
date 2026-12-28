using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GravadorSD.Core;

namespace GravadorSD.App
{
    /// <summary>
    /// Verificar saúde de um cartão/pendrive: teste rápido de capacidade (preserva os dados), varredura de leitura
    /// (não grava) e teste completo (apaga). Mostra o mapa, o veredito e salva o relatório no registro.
    /// </summary>
    internal sealed class HealthForm : Form
    {
        private enum Mode { Quick, Capacity, Surface, Full }

        private readonly IDiskProvider _provider;
        private DiskInfo _disk;
        private readonly string[] _protPaths;
        private readonly Action<string> _log;
        private readonly string _logDir, _backupDir;
        private bool _pendingRecovery;
        private readonly Func<string, bool> _readerBusy;
        private readonly FlatButton _skip;
        private volatile bool _skipReplug;
        private readonly OptionCard _optQuick, _optCapacity, _optSurface, _optFull;
        private readonly Toggle _format, _replug;
        private readonly HealthMap _map;
        private readonly HealthLegend _legend;
        private readonly Label _title, _device;
        private readonly ProgressLine _progress;
        private readonly Label _status, _verdict;
        private readonly TextBox _report;
        private readonly FlatButton _start, _stop, _close;
        private Mode _mode = Mode.Quick;
        private CancellationTokenSource _cts;
        private bool _busy;

        public HealthForm(IDiskProvider provider, DiskInfo disk, string[] protPaths, Action<string> log, string logDir, string backupDir, bool pendingRecovery,
                          Func<string, bool> readerBusy = null)
        {
            _readerBusy = readerBusy ?? (id => false);
            _provider = provider;
            _disk = disk;
            _protPaths = protPaths ?? new string[0];
            _log = log;
            _logDir = logDir;
            _backupDir = backupDir;
            _pendingRecovery = pendingRecovery;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Verificar saúde";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            // Redimensionável: em tela baixa (notebook) a janela não pode ficar atrás da barra de tarefas.
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = true;
            ShowInTaskbar = true;
            Theme.ApplyIcon(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(820, 690);

            // Posições e tamanhos definitivos são calculados em Relayout() (depois da escala de DPI), medindo os textos:
            // com fontes e escalas diferentes no Windows, nada fica cortado.
            _title = new Label { Text = "Verificar saúde", Font = Theme.F(13f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(24, 16), BackColor = Theme.Bg };
            Controls.Add(_title);
            _device = new Label { Text = DeviceText(disk), ForeColor = Theme.Dim, AutoSize = true, Location = new Point(26, 48), BackColor = Theme.Bg };
            Controls.Add(_device);

            _optQuick = new OptionCard("Teste rápido de capacidade  ·  cerca de 1 min  ·  preserva os dados",
                "Grava e confere 576 posições espalhadas pela capacidade informada (como o ValiDrive). Detecta cartão/pendrive falsificado e memória que não guarda dados. O conteúdo original é restaurado.")
            { Location = new Point(24, 78), Size = new Size(772, 74) };
            _optCapacity = new OptionCard("Teste de capacidade real  ·  1 a 5 min  ·  preserva os dados",
                "Mede a capacidade que existe de verdade (como o f3probe): blocos que se identificam espalhados por toda a capacidade, cache esvaziado e o dispositivo retirado e recolocado antes de conferir. Informa a capacidade real exata no final.")
            { Location = new Point(24, 158), Size = new Size(772, 74) };
            _optSurface = new OptionCard("Varredura de leitura  ·  não grava nada",
                "Lê o dispositivo inteiro: velocidade por trecho, trechos lentos (memória desgastada) e ilegíveis. Mostra também se ele trava ou desconecta durante a leitura.")
            { Location = new Point(24, 158), Size = new Size(772, 74) };
            _optFull = new OptionCard("Teste completo  ·  APAGA TODO O DISPOSITIVO",
                "Grava e confere setor por setor o dispositivo inteiro (como o H2testw/F3): capacidade real exata, setores com defeito e velocidades de gravação e leitura. Leva o tempo de gravar e ler tudo.")
            { Location = new Point(24, 238), Size = new Size(772, 74) };
            _optQuick.Click += (s, e) => Pick(Mode.Quick);
            _optCapacity.Click += (s, e) => Pick(Mode.Capacity);
            _optSurface.Click += (s, e) => Pick(Mode.Surface);
            _optFull.Click += (s, e) => Pick(Mode.Full);
            Controls.Add(_optQuick);
            Controls.Add(_optCapacity);
            Controls.Add(_optSurface);
            Controls.Add(_optFull);
            _format = new Toggle("Ao final do teste completo, formatar (rótulo BOOT)", true) { Location = new Point(24, 320) };
            Controls.Add(_format);
            _replug = new Toggle("Pedir para retirar e recolocar o dispositivo durante o teste (resultado definitivo)", true) { Location = new Point(24, 320) };
            Controls.Add(_replug);

            _map = new HealthMap { Location = new Point(24, 356), Size = new Size(420, 236) };
            Controls.Add(_map);
            _legend = new HealthLegend { Location = new Point(456, 356), Size = new Size(340, 120) };
            Controls.Add(_legend);
            _verdict = new Label { Text = "", Font = Theme.F(10.5f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = false, Location = new Point(456, 482), Size = new Size(340, 110), BackColor = Theme.Bg };
            Controls.Add(_verdict);

            _progress = new ProgressLine { Location = new Point(24, 600), Size = new Size(772, 10) };
            Controls.Add(_progress);
            _status = new Label { Text = "Escolha o teste e clique em Iniciar.", ForeColor = Theme.Dim, AutoSize = false, AutoEllipsis = true, Location = new Point(24, 614), Size = new Size(772, 20), BackColor = Theme.Bg };
            Controls.Add(_status);

            _report = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Visible = false,
                Font = new Font("Consolas", 9f), BackColor = Theme.LogBg, ForeColor = Theme.Dim, TabStop = false
            };

            var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Surface };
            _close = new FlatButton("Fechar", ButtonKind.Secondary) { Margin = new Padding(8, 0, 0, 0) };
            _stop = new FlatButton("Parar", ButtonKind.Danger, Glyphs.Stop) { Margin = new Padding(8, 0, 0, 0), Enabled = false };
            _start = new FlatButton("Iniciar", ButtonKind.Primary, Glyphs.Play) { Margin = new Padding(8, 0, 0, 0) };
            var copy = new FlatButton("Ver relatório", ButtonKind.Secondary, Glyphs.Log) { Margin = new Padding(8, 0, 0, 0) };
            _skip = new FlatButton("Pular esta etapa", ButtonKind.Secondary) { Margin = new Padding(8, 0, 0, 0), Visible = false };
            _skip.Click += (s, e) => { _skipReplug = true; _skip.Visible = false; };
            if (_close.Width < 96) _close.Width = 96;
            _close.Click += (s, e) => Close();
            _stop.Click += (s, e) => { if (_cts != null) { _cts.Cancel(); _status.Text = "Parando…"; } };
            _start.Click += async (s, e) => await Start();
            copy.Click += (s, e) => ShowReport();
            bar.Controls.Add(_close);
            bar.Controls.Add(_stop);
            bar.Controls.Add(_start);
            bar.Controls.Add(copy);
            bar.Controls.Add(_skip);
            Controls.Add(bar);
            _bar = bar;

            // Conteúdo numa área com rolagem; a barra de botões fica sempre visível embaixo, mesmo em tela baixa.
            _body = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Bg };
            var content = new System.Collections.Generic.List<Control>();
            foreach (Control c in Controls) if (c != bar) content.Add(c);
            foreach (var c in content) { Controls.Remove(c); _body.Controls.Add(c); }
            Controls.Add(_body);
            _body.BringToFront();
            WireWheel(_body);
            FormClosing += (s, e) =>
            {
                if (!_busy) return;
                e.Cancel = true;
                ModernDialog.Warn(this, "Teste em andamento", "Clique em Parar e espere o teste terminar. No teste rápido, o conteúdo original ainda está sendo restaurado.");
            };
            Pick(Mode.Quick);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);   // a escala de DPI já foi aplicada aqui
            Relayout(true);
            _loaded = true;
        }

        private bool _loaded, _inLayout;
        private Panel _body;
        private FlowLayoutPanel _bar;


        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_loaded && !_inLayout && WindowState != FormWindowState.Minimized) Relayout(false);
        }

        /// <summary>Roda do mouse sobre qualquer parte do conteúdo rola a área (os cartões de opção não rolam sozinhos).</summary>
        private void WireWheel(Control c)
        {
            c.MouseWheel += (s, e) =>
            {
                if (!_body.VerticalScroll.Visible) return;
                int y = Math.Max(0, -_body.AutoScrollPosition.Y - e.Delta / 2);
                _body.AutoScrollPosition = new Point(0, y);
            };
            foreach (Control child in c.Controls) WireWheel(child);
        }

        /// <summary>Janela inteira dentro da área útil da tela (sem passar por baixo da barra de tarefas).</summary>
        private void KeepOnScreen()
        {
            if (WindowState != FormWindowState.Normal) return;
            var wa = Screen.FromControl(this).WorkingArea;
            var b = Bounds;
            if (b.Height > wa.Height) b.Height = wa.Height;
            if (b.Width > wa.Width) b.Width = wa.Width;
            if (b.Bottom > wa.Bottom) b.Y = wa.Bottom - b.Height;
            if (b.Right > wa.Right) b.X = wa.Right - b.Width;
            if (b.Top < wa.Top) b.Y = wa.Top;
            if (b.Left < wa.Left) b.X = wa.Left;
            if (b != Bounds) Bounds = b;
        }

        /// <summary>
        /// Distribui os controles de cima para baixo pelo tamanho real dos textos (fonte e DPI do Windows) e ajusta a
        /// altura da janela para caber tudo, sem passar da área útil da tela.
        /// </summary>
        /// <param name="fit">true: calcula a altura da janela pelo conteúdo (abertura, troca de dispositivo); false: usa o
        /// tamanho que o operador deu à janela e só o mapa cresce ou encolhe.</param>
        private void Relayout(bool fit = true)
        {
            if (_inLayout) return;
            _inLayout = true;
            try { DoRelayout(fit); } finally { _inLayout = false; }
        }

        private void DoRelayout(bool fit)
        {
            float k = Theme.Scale(this);
            Func<float, int> px = v => (int)Math.Round(v * k);
            int pad = px(24), W = ClientSize.Width, inner = W - 2 * pad;
            int barH = _bar.Height;

            SuspendLayout();
            _body.SuspendLayout();
            var scroll = _body.AutoScrollPosition;
            _body.AutoScrollPosition = Point.Empty;   // posições calculadas a partir do topo do conteúdo
            _title.Location = new Point(pad, px(14));
            _device.AutoSize = false;
            _device.Size = new Size(inner, TextRenderer.MeasureText(_device.Text, _device.Font, new Size(inner, 0),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.TextBoxControl).Height + px(2));
            _device.Location = new Point(pad + px(2), _title.Bottom + px(6));
            int y = _device.Bottom + px(10);
            foreach (var card in new[] { _optQuick, _optCapacity, _optSurface, _optFull })
            {
                card.Location = new Point(pad, y);
                card.FitHeight(inner);
                y = card.Bottom + px(6);
            }
            _format.Location = new Point(pad, y);
            _replug.Location = new Point(pad, y);
            // A linha da chave só ocupa espaço quando o teste escolhido tem chave (completo ou capacidade real).
            if (_mode == Mode.Full || _mode == Mode.Capacity) y = Math.Max(_format.Bottom, _replug.Bottom) + px(8);
            else y += px(4);

            int legendW = Math.Max(px(260), inner / 2 - px(20));
            int mapW = inner - legendW - px(12);
            _legend.Location = new Point(pad + mapW + px(12), y);
            _legend.Size = new Size(legendW, _legend.PreferredHeight());
            int verdictH = TextRenderer.MeasureText("A\nA\nA\nA\nA", _verdict.Font).Height + px(4);
            _verdict.Location = new Point(_legend.Left, _legend.Bottom + px(8));
            _verdict.Size = new Size(legendW, verdictH);
            int mapH = Math.Max(px(200), _verdict.Bottom - y);

            int statusH = _status.Font.Height + px(6);
            int tail = px(8) + px(10) + px(4) + statusH + px(8);   // espaços + progresso + situação
            int frame = Height - ClientSize.Height;
            int minMap = Math.Max(px(100), _verdict.Top + _status.Font.Height * 3 - y);   // legenda + 3 linhas de resultado
            int maxBody = Screen.FromControl(this).WorkingArea.Height - frame - barH;
            if (!fit) maxBody = ClientSize.Height - barH;            // tamanho escolhido pelo operador
            int avail = maxBody - tail - y;
            if (!fit || y + mapH + tail > maxBody) mapH = Math.Max(minMap, avail);
            if (_verdict.Bottom > y + mapH) _verdict.Height = Math.Max(_status.Font.Height * 3, y + mapH - _verdict.Top);
            // Mínimo: só a barra de botões e um pedaço do conteúdo; o resto rola.
            MinimumSize = new Size(px(560), barH + frame + px(220));
            _map.Location = new Point(pad, y);
            _map.Size = new Size(mapW, mapH);
            y = Math.Max(_map.Bottom, _verdict.Bottom) + px(8);
            _progress.Location = new Point(pad, y);
            _progress.Size = new Size(inner, px(10));
            _status.Location = new Point(pad, _progress.Bottom + px(4));
            _status.Size = new Size(inner, statusH);
            _body.AutoScrollMinSize = new Size(0, _status.Bottom + px(8));
            _body.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);
            _body.ResumeLayout(true);
            ResumeLayout(true);
            if (fit)
            {
                int want = Math.Min(_status.Bottom + px(8), Math.Max(px(220), maxBody)) + barH;
                ClientSize = new Size(W, want);
                // O sistema pode não dar a altura pedida (tela baixa): refaz com o espaço que de fato existe.
                if (ClientSize.Height < want) DoRelayout(false);
            }
        }

        private void Pick(Mode m)
        {
            if (_busy) return;
            _mode = m;
            _optQuick.Selected = m == Mode.Quick;
            _optCapacity.Selected = m == Mode.Capacity;
            _optSurface.Selected = m == Mode.Surface;
            _optFull.Selected = m == Mode.Full;
            _format.Visible = m == Mode.Full;
            _replug.Visible = m == Mode.Capacity;
            if (_loaded) Relayout(false);
        }

        private string _lastReport = "";

        private void ShowReport()
        {
            if (_lastReport.Length == 0) { ModernDialog.Info(this, "Relatório", "Ainda não há relatório: rode um teste."); return; }
            ModernDialog.Info(this, "Relatório", _lastReport);
        }

        private async Task Start()
        {
            if (_busy) return;
            if (_mode != Mode.Surface && _provider.ProtectedDisks(_protPaths).Contains(_disk.Number))
            {
                ModernDialog.Warn(this, "Dispositivo protegido", "Este disco contém o Windows, o programa ou as imagens e não pode ser usado num teste que grava.");
                return;
            }
            string pend = _pendingRecovery ? "\r\n\r\nAtenção: há arquivos encontrados na recuperação deste cartão que ainda não foram salvos." : "";
            if (_mode == Mode.Quick)
            {
                if (ModernDialog.Show(this, "Teste rápido de capacidade",
                    "O teste grava dados em 576 posições de " + _disk.DisplayName + " e depois devolve o conteúdo original. Antes de gravar, o conteúdo dessas posições é copiado para o computador." +
                    "\r\n\r\nEm cartão falsificado ou com defeito, a devolução pode falhar em algumas posições. Se há arquivos para recuperar, recupere ANTES." + pend,
                    new[] { "Iniciar teste rápido", "Cancelar" }, 0, Theme.Warning, "") != 0) return;
            }
            else if (_mode == Mode.Capacity)
            {
                if (ModernDialog.Show(this, "Teste de capacidade real",
                    "O teste grava blocos de teste espalhados por " + _disk.DisplayName + " e usa uma área de até 128 MB no começo para esvaziar o cache do dispositivo. " +
                    "Antes de gravar, tudo isso é copiado para o computador; no final o conteúdo original é devolvido e conferido." +
                    (_replug.Checked ? "\r\n\r\nDurante o teste o programa vai pedir para RETIRAR e RECOLOCAR o dispositivo (até 2 vezes). Use a mesma porta ou outra; não grave nada nele enquanto isso." : "") +
                    "\r\n\r\nEm cartão falsificado, o que estava na parte que não existe já estava perdido. Se há arquivos para recuperar, recupere ANTES." + pend,
                    new[] { "Iniciar teste", "Cancelar" }, 0, Theme.Warning, "") != 0) return;
            }
            else if (_mode == Mode.Full)
            {
                if (ModernDialog.Show(this, "Teste completo – apaga tudo",
                    "O teste completo grava o dispositivo inteiro e APAGA TODOS OS DADOS de:\r\n\r\n" + _disk.DisplayName + "  ·  " + Fmt.Bytes(_disk.Size) + pend,
                    new[] { "Continuar", "Cancelar" }, 1, Theme.Danger, "") != 0) return;
                if (ModernDialog.Show(this, "Confirmar: apagar o dispositivo",
                    "Todos os dados de " + _disk.DisplayName + " (" + Fmt.Bytes(_disk.Size) + ") serão apagados e não poderão ser recuperados.",
                    new[] { "Apagar e testar", "Cancelar" }, 1, Theme.Danger, "") != 0) return;
            }

            SetBusy(true);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _map.Clear();
            _verdict.Text = "";
            _status.ForeColor = Theme.Dim;
            var mode = _mode;
            bool format = _format.Checked, replug = _replug.Checked;
            Action<string, double> prog = (msg, f) => BeginInvoke((Action)(() => { _status.Text = msg; _progress.Indeterminate = f < 0; if (f >= 0) _progress.Value = (float)f; }));
            try
            {
                var res = await Task.Run(() => Run(mode, format, replug, prog, token));
                Show(res);
            }
            catch (Exception ex)
            {
                var e = ErrorClass.Classify(ex.Message);
                _status.ForeColor = Theme.Danger;
                _status.Text = "Erro: " + e.Title + " – " + ex.Message;
                _verdict.ForeColor = Theme.Danger;
                _verdict.Text = e.Kind == ErrorKind.Swapped
                    ? "O dispositivo foi trocado ou removido depois que esta janela foi aberta. Feche e abra o Verificar saúde de novo com o novo dispositivo."
                    : "Não foi possível testar: " + e.Title + ".\r\n" + e.Action;
                Log("Saúde: " + _disk.DisplayName + ": erro – " + ex.Message);
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                SetBusy(false);
                _seen = null;   // a próxima listagem só atualiza a identidade (retirar/recolocar no teste muda o contador)
            }
        }

        private HealthCheck.Result Run(Mode mode, bool format, bool replug, Action<string, double> prog, CancellationToken ct)
        {
            if (mode == Mode.Capacity)
            {
                prog("Preparando (travando a unidade)…", -1);
                string cbk = Path.Combine(_backupDir, "saude_copia_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bin");
                return HealthCheck.Capacity(OpenSameForWrite, replug ? (Func<int, CancellationToken, bool>)WaitReplug : (n, c) => false, cbk, prog, ct);
            }
            if (mode == Mode.Surface)
            {
                using (var dev = new ResilientDevice(_provider.OpenForRead(_disk), Reopen, ct, m => prog(m, -1)))
                    return HealthCheck.Surface(dev, prog, ct);
            }
            prog("Preparando (travando a unidade)…", -1);
            using (var dev = _provider.OpenForWrite(_disk))
            {
                if (mode == Mode.Quick)
                {
                    string bk = Path.Combine(_backupDir, "saude_copia_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bin");
                    return HealthCheck.Quick(dev, bk, prog, ct);
                }
                var r = HealthCheck.Full(dev, prog, ct);
                if (format && !r.Cancelled)
                {
                    try
                    {
                        prog("Formatando…", -1);
                        var plan = SdFormatter.Format(dev, "BOOT", f => prog("Formatando…", f), CancellationToken.None);
                        r.Details.Add("formatado: " + plan.Layout.Description + ", rótulo BOOT");
                    }
                    catch (Exception ex) { r.Details.Add("não foi possível formatar ao final: " + ex.Message); }
                }
                else if (!r.Cancelled) r.Details.Add("o dispositivo ficou com os dados de teste: formate antes de usar");
                return r;
            }
        }

        /// <summary>O mesmo dispositivo (série, modelo e tamanho; se não tem série, também a mesma porta), em qualquer
        /// número de disco: o Windows pode trocar o número depois de retirar e recolocar.</summary>
        private DiskInfo FindSame(System.Collections.Generic.IEnumerable<DiskInfo> list)
        {
            var d = _disk;
            return list.FirstOrDefault(x => x.MediaPresent && x.Size == d.Size && x.Model == d.Model && x.Serial == d.Serial
                                            && (d.Serial.Length > 0 || x.ReaderId == d.ReaderId));
        }

        private IBlockDevice OpenSameForWrite()
        {
            var cur = FindSame(_provider.Enumerate());
            if (cur == null) throw new IOException("O dispositivo não foi encontrado: ele foi retirado ou trocado [código 433]");
            if (_provider.ProtectedDisks(_protPaths).Contains(cur.Number)) throw new IOException("O disco " + cur.Number + " é protegido (Windows, programa ou imagens).");
            return _provider.OpenForWrite(cur);
        }

        /// <summary>
        /// Etapa de retirar e recolocar (roda na tarefa do teste, com o dispositivo já fechado). Devolve false se o operador
        /// pular a etapa antes de retirar. Se ele clicar em Parar com o dispositivo fora, espera ele voltar (até 5 min)
        /// para o conteúdo original ser devolvido.
        /// </summary>
        private bool WaitReplug(int round, CancellationToken ct)
        {
            _skipReplug = false;
            Action<string, bool> ui = (msg, skip) => BeginInvoke((Action)(() =>
            {
                _verdict.ForeColor = Theme.Warning;
                _verdict.Text = msg;
                _skip.Visible = skip;
                _status.Text = msg;
                _progress.Indeterminate = true;
            }));
            string part = round == 1 ? "" : " (segunda e última vez)";
            ui("RETIRE o dispositivo agora" + part + ".\r\nEspere a luz apagar, se tiver.", true);
            while (FindSame(_provider.Enumerate()) != null)
            {
                ct.ThrowIfCancellationRequested();
                if (_skipReplug) { ui("Etapa pulada: conferindo sem retirar.", false); return false; }
                Thread.Sleep(500);
            }
            ui("Agora COLOQUE o dispositivo de novo" + part + ".", false);
            var limit = DateTime.Now.AddMinutes(5);
            bool cancelled = false;
            while (FindSame(_provider.Enumerate()) == null)
            {
                if (ct.IsCancellationRequested && !cancelled)
                {
                    cancelled = true;
                    ui("Teste parado. Coloque o dispositivo de volta para o conteúdo original ser devolvido.", false);
                }
                if (DateTime.Now > limit) throw new IOException("O dispositivo não voltou em 5 minutos [código 433]");
                Thread.Sleep(500);
            }
            ui("Dispositivo de volta. Conferindo…", false);
            Thread.Sleep(1500);   // o Windows termina de montar o volume
            BeginInvoke((Action)(() => { _verdict.Text = ""; _verdict.ForeColor = Theme.Text; }));
            ct.ThrowIfCancellationRequested();
            return true;
        }

        private static string DeviceText(DiskInfo d)
        {
            return d.DisplayName + "  ·  capacidade informada " + Fmt.Bytes(d.Size) + (string.IsNullOrEmpty(d.Location) ? "" : "  ·  " + d.Location)
                   + (string.IsNullOrEmpty(d.Serial) ? "" : "  ·  série " + d.Serial);
        }

        // ------------------------------------------------------------------ troca automática de dispositivo
        private System.Collections.Generic.HashSet<string> _seen;

        private static string Key(DiskInfo d) { return d.ReaderId + "|" + d.Size + "|" + d.Serial + "|" + d.Model + "|" + d.MediaChangeCount; }

        /// <summary>
        /// Listagem nova de dispositivos (o programa principal varre a cada 0,7 s). Sem teste rodando: se o dispositivo
        /// desta janela saiu e outro entrou, a janela passa a mostrar o novo; se só saiu, avisa e espera.
        /// </summary>
        private void OnDisks(System.Collections.Generic.List<DiskInfo> list)
        {
            if (_busy || IsDisposed) return;
            var avail = list.Where(d => d.MediaPresent && !_readerBusy(d.ReaderId)).ToList();
            var keys = new System.Collections.Generic.HashSet<string>(avail.Select(Key));
            var prev = _seen;
            _seen = keys;
            var same = FindSame(avail);
            if (prev == null) { if (same != null) _disk = same; return; }   // primeira listagem (ou logo depois de um teste)
            if (prev.SetEquals(keys)) return;
            // Leitor de cartão: outro cartão do mesmo modelo e tamanho só se distingue pelo contador de troca de mídia.
            bool swapped = same != null && same.MediaChangeCount >= 0 && _disk.MediaChangeCount >= 0 && same.MediaChangeCount != _disk.MediaChangeCount;
            if (same != null && !swapped)
            {
                _disk = same;
                if (!_start.Enabled)
                {
                    _start.Enabled = true;
                    _status.ForeColor = Theme.Dim;
                    _status.Text = "Dispositivo de volta. Escolha o teste e clique em Iniciar.";
                }
                return;
            }
            var fresh = swapped ? same : avail.FirstOrDefault(d => !prev.Contains(Key(d)));
            if (fresh != null)
            {
                _disk = fresh;
                _pendingRecovery = false;
                _device.Text = DeviceText(fresh);
                _map.Clear();
                _verdict.Text = "";
                _progress.Value = 0;
                _lastReport = "";
                _start.Enabled = true;
                _status.ForeColor = Theme.Dim;
                _status.Text = "Dispositivo trocado: " + fresh.DisplayName + " · " + Fmt.Bytes(fresh.Size) + ". Escolha o teste e clique em Iniciar.";
                Relayout(false);   // mantém o tamanho que o operador escolheu
            }
            else
            {
                _start.Enabled = false;
                _status.ForeColor = Theme.Warning;
                _status.Text = "O dispositivo foi retirado. Coloque um cartão ou pendrive para testar.";
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            KeepOnScreen();
            Relayout(false);   // depois de encaixar na tela, distribui pelo tamanho real
            DiskWatch.Changed += OnDisks;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            DiskWatch.Changed -= OnDisks;
            base.OnFormClosed(e);
        }

        private IBlockDevice Reopen()
        {
            var cur = _provider.Enumerate().FirstOrDefault(x => x.ReaderId == _disk.ReaderId && x.MediaPresent && x.Size == _disk.Size
                                                               && x.Model == _disk.Model && x.Serial == _disk.Serial);
            return cur == null ? null : _provider.OpenForRead(cur);
        }

        private void Show(HealthCheck.Result r)
        {
            _map.SetMap(r.Map);
            _progress.Value = 1;
            _verdict.ForeColor = r.Level == 0 ? Theme.Success : r.Level == 1 ? Theme.Warning : Theme.Danger;
            _verdict.Text = r.Verdict;
            _status.ForeColor = Theme.Dim;
            string text = r.Text(_disk.DisplayName + " · " + (_disk.Location ?? "") + (string.IsNullOrEmpty(_disk.Serial) ? "" : " · série " + _disk.Serial));
            _lastReport = text;
            string file = "";
            try
            {
                Directory.CreateDirectory(_logDir);
                file = Path.Combine(_logDir, "saude_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                File.WriteAllText(file, text.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"), new System.Text.UTF8Encoding(true));
            }
            catch { file = ""; }
            _status.Text = (r.Cancelled ? "Interrompido. " : "Concluído em " + HealthCheck.Fmt(r.Elapsed) + ". ") + (file.Length > 0 ? "Relatório salvo em " + file : "");
            Log("Saúde: " + _disk.DisplayName + " – " + r.Test + ": " + r.Verdict + (file.Length > 0 ? " (relatório " + Path.GetFileName(file) + ")" : ""));
        }

        private void Log(string s) { if (_log != null) _log(s); }

        private void SetBusy(bool b)
        {
            _busy = b;
            _progress.Running = b;
            _start.Enabled = !b;
            _stop.Enabled = b;
            _close.Enabled = !b;
            _optQuick.Available = _optCapacity.Available = _optSurface.Available = _optFull.Available = !b;
            _replug.Enabled = _format.Enabled = !b;
            Pick(_mode);
        }
    }

    /// <summary>Mapa de 32 × 18 quadros (576), na ordem de endereço, com a cor de cada resultado.</summary>
    internal sealed class HealthMap : SmoothControl
    {
        private HealthCheck.CellState[] _map = new HealthCheck.CellState[HealthCheck.Cells];
        public void Clear() { _map = new HealthCheck.CellState[HealthCheck.Cells]; Invalidate(); }
        public void SetMap(HealthCheck.CellState[] m) { _map = m ?? new HealthCheck.CellState[HealthCheck.Cells]; Invalidate(); }

        public static Color ColorOf(HealthCheck.CellState s)
        {
            switch (s)
            {
                case HealthCheck.CellState.Ok: return Theme.Success;
                case HealthCheck.CellState.Lento: return Theme.Warning;
                case HealthCheck.CellState.ErroLeitura: return Theme.Hex(0x3B82F6);
                case HealthCheck.CellState.ErroGravacao: return Theme.Hex(0xEAB308);
                case HealthCheck.CellState.SemArmazenamento: return Theme.Danger;
                case HealthCheck.CellState.Duplicado: return Theme.Hex(0xA855F7);
                case HealthCheck.CellState.AntigoIlegivel: return Theme.Hex(0xF97316);
                default: return Theme.Surface2;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            const int cols = 32, rows = 18;
            float cw = Width / (float)cols, ch = Height / (float)rows, gap = Math.Max(1f, Math.Min(cw, ch) * 0.12f);
            for (int i = 0; i < HealthCheck.Cells; i++)
            {
                int r = i / cols, c = i % cols;
                using (var b = new SolidBrush(ColorOf(_map[i])))
                    g.FillRectangle(b, c * cw + gap / 2, r * ch + gap / 2, cw - gap, ch - gap);
            }
        }
    }

    internal sealed class HealthLegend : SmoothControl
    {
        private const int Items = 8;
        private float LineHeight() { return Math.Max(17 * Theme.Scale(this), Font.GetHeight() + 4 * Theme.Scale(this)); }
        public int PreferredHeight() { return (int)Math.Ceiling(LineHeight() * Items) + 2; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = Prep(e);
            float s = Theme.Scale(this);
            var items = new[]
            {
                Tuple.Create(HealthCheck.CellState.Ok, "Bom"),
                Tuple.Create(HealthCheck.CellState.Lento, "Lento"),
                Tuple.Create(HealthCheck.CellState.SemArmazenamento, "Não guarda dados / erro nos dados"),
                Tuple.Create(HealthCheck.CellState.Duplicado, "Endereço repetido (falsificado)"),
                Tuple.Create(HealthCheck.CellState.ErroLeitura, "Erro de leitura"),
                Tuple.Create(HealthCheck.CellState.ErroGravacao, "Erro de gravação"),
                Tuple.Create(HealthCheck.CellState.AntigoIlegivel, "Dado antigo ilegível (regravou certo)"),
                Tuple.Create(HealthCheck.CellState.NaoTestado, "Não testado / não lido"),
            };
            float y = 0, sq = 11 * s, lh = LineHeight();
            using (var tb = new SolidBrush(Theme.Dim))
                foreach (var it in items)
                {
                    using (var b = new SolidBrush(HealthMap.ColorOf(it.Item1))) g.FillRectangle(b, 0, y + (lh - sq) / 2, sq, sq);
                    g.DrawString(it.Item2, Font, tb, sq + 8 * s, y);
                    y += lh;
                }
        }
    }
}
