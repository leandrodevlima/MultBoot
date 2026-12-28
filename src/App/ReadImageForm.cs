using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using GravadorSD.Core;

namespace GravadorSD.App
{
    /// <summary>Escolhas da leitura do cartão para .img: arquivo, alcance (partições ou cartão inteiro) e verificação.</summary>
    internal sealed class ReadImageForm : Form
    {
        public string ImagePath { get; private set; }
        public long Length { get; private set; }
        public bool Verify { get; private set; }
        public bool WholeCard { get; private set; }
        public bool SaveSha { get; private set; }

        private readonly long _partEnd, _cardLen;
        private readonly Func<string, bool> _onSourceCard;
        private readonly OptionCard _optParts, _optWhole;
        private readonly Toggle _verify, _sha;
        private readonly TextField _path;
        private bool _whole;

        public ReadImageForm(string slotName, DiskInfo disk, long partitionsEnd, string partitionsText, string defaultPath, bool saveSha, Func<string, bool> onSourceCard)
        {
            _partEnd = partitionsEnd;
            _cardLen = disk.Size;
            _onSourceCard = onSourceCard;
            _whole = partitionsEnd <= 0 || partitionsEnd >= disk.Size;

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Ler cartão para arquivo .img";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            Theme.ApplyIcon(this);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(640, 530);

            Controls.Add(new Label { Text = "Ler cartão para arquivo .img", Font = Theme.F(13f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(24, 18), BackColor = Theme.Bg });
            Controls.Add(new Label
            {
                Text = slotName + "  ·  " + disk.DisplayName + "  ·  " + Fmt.Bytes(disk.Size) + "\r\nO cartão é apenas lido; nada é gravado nele.",
                ForeColor = Theme.Dim, AutoSize = true, Location = new Point(26, 52), BackColor = Theme.Bg
            });

            bool partsOk = partitionsEnd > 0 && partitionsEnd < disk.Size;
            _optParts = new OptionCard(
                "Só até o fim das partições  ·  " + (partitionsEnd > 0 ? Fmt.Bytes(partitionsEnd) : "—"),
                partsOk ? "Recomendado. Igual ao \"Read Only Allocated Partitions\" do Win32 Disk Imager: a imagem\r\nfica menor e grava de volta em cartões do mesmo tamanho ou maiores.\r\nCartão com " + partitionsText + "."
                        : partitionsEnd >= disk.Size ? "As partições vão até o fim do cartão: é o mesmo que ler o cartão inteiro."
                        : "O cartão não tem tabela de partições: só é possível ler o cartão inteiro.")
            { Location = new Point(24, 100), Size = new Size(592, 106), Available = partsOk };
            _optWhole = new OptionCard("Cartão inteiro  ·  " + Fmt.Bytes(disk.Size),
                "Cópia exata do cartão todo, inclusive a área depois das partições.\r\nA imagem só grava de volta em cartões com pelo menos esse tamanho.")
            { Location = new Point(24, 216), Size = new Size(592, 80) };
            _optParts.Click += (s, e) => { if (_optParts.Available) { _whole = false; Sync(); } };
            _optWhole.Click += (s, e) => { _whole = true; Sync(); };
            Controls.Add(_optParts);
            Controls.Add(_optWhole);

            _verify = new Toggle("Verificar depois de ler (relê o cartão e compara com o arquivo)", true) { Location = new Point(24, 312) };
            Controls.Add(_verify);
            _sha = new Toggle("Salvar arquivo .sha256 junto da imagem (para conferir a imagem depois)", saveSha) { Location = new Point(24, 352) };
            Controls.Add(_sha);

            Controls.Add(new Label { Text = "Salvar em", ForeColor = Theme.Dim, AutoSize = true, Location = new Point(26, 400), BackColor = Theme.Bg });
            _path = new TextField(440) { Location = new Point(24, 422) };
            _path.Box.Text = defaultPath;
            Controls.Add(_path);
            var browse = new FlatButton("Escolher…", ButtonKind.Secondary, Glyphs.Folder) { Location = new Point(476, 420), Height = 40 };
            browse.Click += (s, e) => Browse();
            Controls.Add(browse);

            var bar = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom, Height = 60, Padding = new Padding(16, 12, 16, 12), BackColor = Theme.Surface };
            var cancel = new FlatButton("Cancelar", ButtonKind.Secondary) { Margin = new Padding(8, 0, 0, 0) };
            var ok = new FlatButton("Ler cartão", ButtonKind.Primary, Glyphs.Play) { Margin = new Padding(8, 0, 0, 0) };
            if (cancel.Width < 96) cancel.Width = 96;
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            ok.Click += (s, e) => Accept();
            bar.Controls.Add(cancel);
            bar.Controls.Add(ok);
            Controls.Add(bar);
            KeyPreview = true;
            KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
            Sync();
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.DarkTitleBar(this); }

        private void Sync()
        {
            _optParts.Selected = !_whole;
            _optWhole.Selected = _whole;
        }

        private void Browse()
        {
            using (var d = new SaveFileDialog { Filter = "Imagem de disco (*.img)|*.img|Todos os arquivos (*.*)|*.*", Title = "Salvar imagem do cartão", OverwritePrompt = true, AddExtension = true, DefaultExt = "img" })
            {
                try
                {
                    string cur = _path.Box.Text.Trim();
                    if (cur.Length > 0)
                    {
                        string dir = Path.GetDirectoryName(cur);
                        if (Directory.Exists(dir)) d.InitialDirectory = dir;
                        d.FileName = Path.GetFileName(cur);
                    }
                }
                catch { }
                if (d.ShowDialog(this) == DialogResult.OK) _path.Box.Text = d.FileName;
            }
        }

        private void Accept()
        {
            string p = _path.Box.Text.Trim().Trim('"');
            long len = _whole ? _cardLen : _partEnd;
            try
            {
                if (p.Length == 0 || !Path.IsPathRooted(p)) { ModernDialog.Warn(this, "Arquivo de destino", "Informe o caminho completo do arquivo (ex.: C:\\Imagens\\cartao.img)."); return; }
                if (Path.GetExtension(p).Length == 0) p += ".img";
                p = Path.GetFullPath(p);
                string dir = Path.GetDirectoryName(p);
                // Confere ANTES de criar qualquer pasta: criar a pasta no próprio cartão já gravaria nele.
                if (_onSourceCard(p))
                {
                    ModernDialog.Warn(this, "Destino no próprio cartão", "O arquivo ficaria dentro do cartão que está sendo lido. Escolha uma pasta em outra unidade.");
                    return;
                }
                Directory.CreateDirectory(dir);
                var drive = new DriveInfo(Path.GetPathRoot(p));
                long free = drive.IsReady ? drive.AvailableFreeSpace : long.MaxValue;
                if (File.Exists(p)) free += new FileInfo(p).Length;
                if (free < len + (64L << 20))
                {
                    ModernDialog.Warn(this, "Pouco espaço", "A imagem terá " + Fmt.Bytes(len) + " e a unidade " + drive.Name + " tem " + Fmt.Bytes(drive.AvailableFreeSpace) + " livres.");
                    return;
                }
                if (drive.IsReady && (drive.DriveFormat == "FAT32" || drive.DriveFormat == "FAT") && len > uint.MaxValue)
                {
                    ModernDialog.Warn(this, "Unidade FAT32", "A unidade " + drive.Name + " é FAT32, que não aceita arquivos acima de 4 GB. Escolha outra unidade (NTFS ou exFAT).");
                    return;
                }
                if (File.Exists(p) && ModernDialog.Show(this, "Arquivo já existe", "Substituir " + Path.GetFileName(p) + "?", new[] { "Substituir", "Cancelar" }, 1, Theme.Warning, "") != 0)
                    return;
            }
            catch (Exception ex)
            {
                ModernDialog.Warn(this, "Arquivo de destino", ex.Message);
                return;
            }
            ImagePath = p;
            Length = len;
            Verify = _verify.Checked;
            SaveSha = _sha.Checked;
            WholeCard = _whole;
            DialogResult = DialogResult.OK;
            Close();
        }

    }

    /// <summary>Opção selecionável em forma de cartão (título e explicação).</summary>
    internal sealed class OptionCard : Card
    {
        private bool _selected;
        private readonly Label _t, _d;

        public OptionCard(string title, string detail)
        {
            Padding = new Padding(16, 10, 16, 10);
            Cursor = Cursors.Hand;
            _t = new Label { Text = title, Font = Theme.F(10.5f, FontStyle.Bold), ForeColor = Theme.Text, AutoSize = true, Location = new Point(40, 10), BackColor = Theme.Surface };
            _d = new Label { Text = detail, ForeColor = Theme.Dim, AutoSize = true, Location = new Point(40, 36), BackColor = Theme.Surface };
            Controls.Add(_t);
            Controls.Add(_d);
            _t.Click += (s, e) => OnClick(e);
            _d.Click += (s, e) => OnClick(e);
        }

        /// <summary>Ajusta a largura e a altura pelo texto: a descrição quebra em quantas linhas precisar.</summary>
        public void FitHeight(int width)
        {
            float k = Theme.Scale(this);
            Width = width;
            // Mede o texto com quebra de linha (não depende do AutoSize, que varia entre Windows e Mono).
            const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.TextBoxControl;
            int wt = Math.Max(10, width - _t.Left - (int)(16 * k)), wd = Math.Max(10, width - _d.Left - (int)(16 * k));
            _t.AutoSize = false;
            _t.Size = new Size(wt, TextRenderer.MeasureText(_t.Text, _t.Font, new Size(wt, 0), wrap).Height + (int)(2 * k));
            _d.AutoSize = false;
            _d.Size = new Size(wd, TextRenderer.MeasureText(_d.Text, _d.Font, new Size(wd, 0), wrap).Height + (int)(2 * k));
            _d.Top = _t.Bottom + (int)(4 * k);
            Height = _d.Bottom + (int)(12 * k);
        }

        public bool Selected
        {
            get { return _selected; }
            set { _selected = value; Stroke = value ? Theme.Accent : Theme.Border; Invalidate(); }
        }

        private bool _available = true;

        /// <summary>Opção que não se aplica a este cartão: fica apagada e não pode ser escolhida.</summary>
        public bool Available
        {
            get { return _available; }
            set
            {
                _available = value;
                _t.ForeColor = value ? Theme.Text : Theme.Faint;
                _d.ForeColor = value ? Theme.Dim : Theme.Faint;
                Cursor = _t.Cursor = _d.Cursor = value ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float k = Theme.Scale(this);
            var r = new RectangleF(16 * k, 13 * k, 16 * k, 16 * k);
            using (var pen = new Pen(_selected ? Theme.Accent : _available ? Theme.Dim : Theme.Border, 1.6f * k)) g.DrawEllipse(pen, r);
            if (_selected)
                using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, r.X + 4 * k, r.Y + 4 * k, r.Width - 8 * k, r.Height - 8 * k);
        }
    }
}
