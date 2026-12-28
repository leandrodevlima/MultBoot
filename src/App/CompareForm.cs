using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GravadorSD.Core;

namespace GravadorSD.App
{
    /// <summary>
    /// Lê a formatação presente num cartão (ex.: feita pelo SD Card Formatter) e compara com a
    /// que este programa gera. Somente leitura: não grava nada no cartão.
    /// </summary>
    public sealed class CompareForm : Form
    {
        private readonly IDiskProvider _provider;
        private readonly string _logDir;
        private readonly List<DiskInfo> _disks;
        private readonly Picker _disk;
        private readonly TextField _label;
        private readonly TextBox _report;
        private readonly FlatButton _run, _save;
        private readonly Label _result;
        private DiskInfo _selected;
        private FormatCompare.Result _last;
        private DiskInfo _lastDisk;

        public CompareForm(IDiskProvider provider, List<DiskInfo> disks, string label, string logDir)
        {
            _provider = provider;
            _logDir = logDir;
            _disks = disks;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Comparar formatação";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            ClientSize = new Size(940, 640);
            MinimumSize = new Size(760, 500);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Theme.ApplyIcon(this);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(22, 16, 22, 20), BackColor = Theme.Bg };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);

            var head = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0) };
            head.Controls.Add(new Label { Text = "Comparar com o SD Card Formatter", Font = Theme.F(15f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(0, 0), BackColor = Theme.Bg });
            head.Controls.Add(new Label
            {
                Text = "Formate um cartão no SD Card Formatter (formatação rápida, mesmo rótulo), escolha-o abaixo e clique em Comparar.\r\nO cartão é apenas lido; nada é gravado.",
                Font = Theme.F(9.25f), ForeColor = Theme.Dim, AutoSize = true, Location = new Point(2, 32), BackColor = Theme.Bg
            });
            root.Controls.Add(head, 0, 0);

            var card = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8), Padding = new Padding(14, 12, 14, 12) };
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, BackColor = Theme.Surface, Margin = new Padding(0) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _disk = new Picker { Dock = DockStyle.Fill, Glyph = Glyphs.Sd, Placeholder = "Nenhum cartão disponível", Margin = new Padding(0, 0, 16, 0) };
            _disk.Click += (s, e) => ShowMenu();
            _label = new TextField(110) { Margin = new Padding(0, 5, 14, 0) };
            _label.Box.Text = label;
            _label.Box.MaxLength = 11;
            _run = new FlatButton("Comparar", ButtonKind.Primary, Glyphs.Compare) { Height = 42, Margin = new Padding(0, 2, 8, 0) };
            _save = new FlatButton("Salvar relatório", ButtonKind.Secondary, Glyphs.Save) { Height = 42, Enabled = false, Margin = new Padding(0, 2, 0, 0) };
            row.Controls.Add(_disk, 0, 0);
            row.Controls.Add(new Label { Text = "Rótulo", ForeColor = Theme.Dim, AutoSize = true, Margin = new Padding(0, 14, 8, 0), BackColor = Theme.Surface }, 1, 0);
            row.Controls.Add(_label, 2, 0);
            row.Controls.Add(_run, 3, 0);
            row.Controls.Add(_save, 4, 0);
            card.Controls.Add(row);
            root.Controls.Add(card, 0, 1);

            _result = new Label { Dock = DockStyle.Fill, Font = Theme.F(11f, FontStyle.Bold), ForeColor = Theme.Dim, TextAlign = ContentAlignment.MiddleLeft, BackColor = Theme.Bg, Text = "" };
            root.Controls.Add(_result, 0, 2);

            var logCard = new Card { Dock = DockStyle.Fill, Fill = Theme.LogBg, BackColor = Theme.LogBg, Margin = new Padding(0), Padding = new Padding(14, 10, 6, 10) };
            _report = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9.5f), BackColor = Theme.LogBg, ForeColor = Theme.Text };
            logCard.Controls.Add(_report);
            root.Controls.Add(logCard, 0, 3);
            ResumeLayout(true);

            if (disks.Count > 0) Select(disks[0]);
            _run.Click += async (s, e) => await RunCompare();
            _save.Click += (s, e) => Save();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }

        private void Select(DiskInfo d)
        {
            _selected = d;
            _disk.Set(d.DisplayName, d.CardText + (d.Location.Length > 0 ? " · " + d.Location : ""), false);
        }

        private void ShowMenu()
        {
            if (_disks.Count == 0) return;
            var m = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), Font = Theme.F(9.5f), ShowCheckMargin = true, ShowImageMargin = false };
            foreach (var d in _disks)
            {
                var disk = d;
                var it = new ToolStripMenuItem(disk.ToString()) { Checked = _selected != null && _selected.ReaderId == disk.ReaderId };
                it.Click += (a, b) => Select(disk);
                m.Items.Add(it);
            }
            m.Show(_disk, new Point(0, _disk.Height + 2));
        }

        private async Task RunCompare()
        {
            var d = _selected;
            if (d == null) { _report.Text = "Nenhum cartão disponível."; return; }
            string label = _label.Box.Text.Trim();
            _run.Enabled = _save.Enabled = false;
            _result.ForeColor = Theme.Dim;
            _result.Text = "Lendo o cartão…";
            _report.Text = "";
            try
            {
                var res = await Task.Run(() =>
                {
                    using (var dev = _provider.OpenForRead(d)) return FormatCompare.Run(dev, label, CancellationToken.None);
                });
                _last = res;
                _lastDisk = d;
                _report.Text = d + Environment.NewLine + Environment.NewLine + res.Report.Replace("\r\n", "\n").Replace("\n", "\r\n");
                _result.ForeColor = res.Identical ? Theme.Success : Theme.Warning;
                _result.Text = res.Identical ? "Idêntico ao cartão — a formatação deste programa é igual byte a byte."
                                             : res.Differences + " byte(s) diferentes — salve o relatório para análise.";
                _save.Enabled = true;
            }
            catch (Exception ex)
            {
                _result.ForeColor = Theme.Danger;
                _result.Text = "Erro ao ler o cartão.";
                _report.Text = ex.Message;
            }
            finally { _run.Enabled = true; }
        }

        private void Save()
        {
            if (_last == null) return;
            try
            {
                Directory.CreateDirectory(_logDir);
                string baseName = Path.Combine(_logDir, "comparacao_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + (_lastDisk.Size / 512));
                File.WriteAllText(baseName + ".txt", _report.Text);
                using (var fs = File.Create(baseName + "_setores.bin.gz"))
                using (var gz = new GZipStream(fs, CompressionMode.Compress))
                    gz.Write(_last.CardRegion, 0, _last.CardRegion.Length);
                ModernDialog.Info(this, "Relatório salvo", baseName + ".txt\n" + baseName + "_setores.bin.gz");
            }
            catch (Exception ex)
            {
                ModernDialog.Warn(this, "Falha ao salvar", ex.Message);
            }
        }
    }
}
