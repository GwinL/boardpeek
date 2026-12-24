// 畫面：偵測滑鼠是否停在左側頭像上，並顯示陣容。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("BoardPeek")]
[assembly: AssemblyVersion("0.4.0.0")]

namespace BoardPeek
{
    static class Win
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, uint f, StringBuilder s, ref uint n);

        // 只問「這個程式的檔案在哪裡」，不讀遊戲記憶體
        public static string PathOf(uint pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return "";
            try { var s = new StringBuilder(1024); uint n = 1024; return QueryFullProcessImageName(h, 0, s, ref n) ? s.ToString() : ""; }
            finally { CloseHandle(h); }
        }
        public static Rectangle Client(IntPtr h)
        {
            RECT r; var p = new POINT();
            if (!GetClientRect(h, out r) || !ClientToScreen(h, ref p)) return Rectangle.Empty;
            return new Rectangle(p.X, p.Y, r.R, r.B);
        }
    }

    // 左側頭像欄的位置。以遊戲畫面「高度」為單位，X 從畫面正中央算起，所以換解析度也能用
    class Strip
    {
        public double X = -0.665, Y = 0.15, W = 0.125, H = 0.69;
        public Rectangle On(Rectangle g)
        {
            return new Rectangle((int)(g.X + g.Width / 2.0 + X * g.Height), (int)(g.Y + Y * g.Height), (int)(W * g.Height), (int)(H * g.Height));
        }
        public void From(Rectangle r, Rectangle g)
        {
            double h = g.Height;
            X = (r.X - g.X - g.Width / 2.0) / h; Y = (r.Y - g.Y) / h; W = r.Width / h; H = r.Height / h;
        }
        static string FilePath { get { return Path.Combine(App.Home, "position.txt"); } }
        public void Save() { File.WriteAllText(FilePath, string.Join(" ", new[] { X, Y, W, H }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)).ToArray())); }
        public static Strip Load()
        {
            var s = new Strip();
            try
            {
                var v = File.ReadAllText(FilePath).Split(' ').Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToArray();
                if (v.Length == 4 && v[2] > 0.01 && v[3] > 0.1) { s.X = v[0]; s.Y = v[1]; s.W = v[2]; s.H = v[3]; }
            }
            catch (Exception) { }
            return s;
        }
    }

    // 卡圖：第一次用到才下載，之後存在電腦裡。抓不到就只顯示卡名
    class Art
    {
        readonly Dictionary<string, Bitmap> have = new Dictionary<string, Bitmap>();
        readonly Dictionary<string, DateTime> asked = new Dictionary<string, DateTime>();
        readonly string dir;
        public volatile bool Changed;
        public Art(string d) { dir = d; Directory.CreateDirectory(dir); }
        public Bitmap Get(string id)
        {
            if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, "^[A-Za-z0-9_]+$")) return null;
            lock (have)
            {
                Bitmap b; DateTime t;
                if (have.TryGetValue(id, out b)) return b;
                if (asked.TryGetValue(id, out t) && DateTime.UtcNow - t < TimeSpan.FromMinutes(2)) return null;
                asked[id] = DateTime.UtcNow;
            }
            ThreadPool.QueueUserWorkItem(delegate { Load(id); });
            return null;
        }
        void Load(string id)
        {
            try
            {
                string f = Path.Combine(dir, id + ".jpg");
                byte[] data;
                if (File.Exists(f)) data = File.ReadAllBytes(f);
                else
                {
                    var q = (HttpWebRequest)WebRequest.Create("https://art.hearthstonejson.com/v1/256x/" + id + ".jpg");
                    q.UserAgent = "BoardPeek/0.1"; q.Timeout = 10000;
                    using (var r = q.GetResponse()) using (var s = r.GetResponseStream()) using (var m = new MemoryStream()) { s.CopyTo(m); data = m.ToArray(); }
                    using (var test = Image.FromStream(new MemoryStream(data))) { }
                    File.WriteAllBytes(f, data);
                }
                Bitmap b;
                using (var m = new MemoryStream(data)) using (var i = Image.FromStream(m)) b = new Bitmap(i);
                lock (have) have[id] = b;
                Changed = true;
            }
            catch (Exception) { }
        }
    }

    // 要畫的一列：一位英雄 + 他上次的陣容
    class Row { public string HeroCard, HeroName, Note; public List<Minion> Minions; public List<string> Names; }

    static class Painter
    {
        static readonly Color Back = Color.FromArgb(24, 27, 38), Line = Color.FromArgb(74, 80, 104), Ink = Color.FromArgb(244, 240, 228),
            Dim = Color.FromArgb(170, 176, 196), Gold = Color.FromArgb(246, 196, 72);
        public static Size Measure(List<Row> rows, float u)
        {
            return new Size((int)(u * 100), (int)(rows.Sum(r => RowH(r)) * u + u * 1.5f));
        }
        static float RowH(Row r) { return r.Minions != null && r.Minions.Count > 0 ? 25.5f : 7f; }

        public static void Draw(Graphics g, List<Row> rows, float u, Func<string, Bitmap> art)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var size = Measure(rows, u);
            g.Clear(Back);
            using (var p = new Pen(Line, Math.Max(1, u * 0.25f))) g.DrawRectangle(p, 0, 0, size.Width - 1, size.Height - 1);
            float y = u * 0.7f;
            foreach (var r in rows)
            {
                Header(g, r, y, u, art);
                if (r.Minions != null)
                {
                    float w = 13.6f * u, x = (size.Width - w * r.Minions.Count) / 2;
                    for (int i = 0; i < r.Minions.Count; i++) Card(g, r.Minions[i], r.Names[i], x + w * i, y + 6.5f * u, w, u, art);
                }
                y += RowH(r) * u;
            }
        }
        static Font F(float px, bool bold) { return new Font(App.FontName, Math.Max(8, px), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

        // 名字太長就縮小字，縮到底還放不下才會截掉
        static Font Fit(Graphics g, string s, float px, float max)
        {
            var f = F(px, false);
            float w = g.MeasureString(s, f, 9999, StringFormat.GenericTypographic).Width * 1.08f;
            if (w <= max) return f;
            f.Dispose();
            return F(Math.Max(px * 0.68f, px * max / w), false);
        }

        static void Header(Graphics g, Row r, float y, float u, Func<string, Bitmap> art)
        {
            var box = new RectangleF(2 * u, y + 0.4f * u, 5 * u, 5 * u);
            using (var path = new GraphicsPath()) { path.AddEllipse(box); Picture(g, path, box, art(r.HeroCard)); }
            using (var f = F(2.9f * u, true)) using (var f2 = F(2.3f * u, false)) using (var b = new SolidBrush(Ink)) using (var d = new SolidBrush(Dim))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(r.HeroName, f, b, new RectangleF(8 * u, y, 58 * u, 6 * u), sf);
                sf.Alignment = StringAlignment.Far;
                g.DrawString(r.Note, f2, d, new RectangleF(60 * u, y, 38 * u, 6 * u), sf);
            }
        }
        public static void Picture(Graphics g, GraphicsPath path, RectangleF box, Bitmap b)
        {
            using (var bg = new SolidBrush(Color.FromArgb(52, 58, 80))) g.FillPath(bg, path);
            if (b == null) return;
            var st = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            // 裁掉原圖兩側的白邊，取中間偏上的正方形
            float s = b.Width * 0.78f; float ratio = box.Height / box.Width, sw = ratio > 1 ? s / ratio : s, sh = ratio > 1 ? s : s * ratio;
            lock (b) g.DrawImage(b, box, new RectangleF((b.Width - sw) / 2, b.Height * 0.06f, sw, sh), GraphicsUnit.Pixel);
            g.Restore(st);
        }
        static void Card(Graphics g, Minion m, string name, float x, float y, float w, float u, Func<string, Bitmap> art)
        {
            var o = new RectangleF(x + w / 2 - 4.5f * u, y + 0.6f * u, 9 * u, 11.2f * u);
            if (m.Taunt)
                using (var b = new SolidBrush(Color.FromArgb(142, 150, 170)))
                {
                    var t = RectangleF.Inflate(o, 1.0f * u, 0.7f * u);
                    g.FillPolygon(b, new[] { new PointF(t.X, t.Y + u), new PointF(t.X + t.Width / 2, t.Y), new PointF(t.Right, t.Y + u), new PointF(t.Right, t.Y + t.Height * 0.62f), new PointF(t.X + t.Width / 2, t.Bottom + 0.5f * u), new PointF(t.X, t.Y + t.Height * 0.62f) });
                }
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(o);
                Picture(g, path, o, art(m.CardId));
                using (var p = new Pen(m.Golden ? Gold : Color.FromArgb(96, 102, 124), u * (m.Golden ? 0.75f : 0.45f))) g.DrawPath(p, path);
                if (m.Shield)
                    using (var p = new Pen(Color.FromArgb(235, 190, 236, 255), u * 0.6f)) g.DrawEllipse(p, RectangleF.Inflate(o, 0.75f * u, 0.75f * u));
            }
            Stat(g, m.Atk, x + w / 2 - 4.3f * u, y + 10.6f * u, u, Color.FromArgb(196, 140, 24));
            Stat(g, m.Health, x + w / 2 + 4.3f * u, y + 10.6f * u, u, Color.FromArgb(184, 40, 44));
            using (var c = new StringFormat { Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            using (var f = Fit(g, name, 1.9f * u, w - 0.3f * u)) using (var b = new SolidBrush(m.Golden ? Gold : Ink)) using (var k = new SolidBrush(Dim)) using (var f2 = F(1.7f * u, false))
            {
                g.DrawString(name, f, b, new RectangleF(x - 0.2f * u, y + 13f * u, w + 0.4f * u, 3f * u), c);
                g.DrawString(Words(m), f2, k, new RectangleF(x - 0.2f * u, y + 15.7f * u, w + 0.4f * u, 2.8f * u), c);
            }
        }
        // 嘲諷、聖盾已經畫在圖上，仍寫字，避免看錯
        static string Words(Minion m)
        {
            var w = new List<string>();
            if (m.Shield) w.Add("聖盾術"); if (m.Taunt) w.Add("嘲諷"); if (m.Venom) w.Add("毒素"); if (m.Poison) w.Add("致命劇毒");
            if (m.Reborn) w.Add("重生"); if (m.Windfury) w.Add("風怒"); if (m.Stealth) w.Add("潛行");
            return string.Join("·", w.ToArray());
        }
        static void Stat(Graphics g, int v, float cx, float cy, float u, Color c)
        {
            string s = v >= 10000 ? (v / 1000) + "k" : v.ToString();
            float w = Math.Max(4.2f, 1.6f + s.Length * 1.5f) * u, h = 3.7f * u;
            var r = new RectangleF(cx - w / 2, cy - h / 2, w, h);
            using (var p = new GraphicsPath())
            {
                p.AddArc(r.X, r.Y, h, h, 90, 180); p.AddArc(r.Right - h, r.Y, h, h, 270, 180); p.CloseFigure();
                using (var b = new SolidBrush(c)) g.FillPath(b, p);
                using (var e = new Pen(Color.FromArgb(24, 27, 38), 0.35f * u)) g.DrawPath(e, p);
            }
            using (var f = F(2.6f * u, true)) using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip })
                g.DrawString(s, f, Brushes.White, r, sf);
        }
    }

    // 陣容小窗：滑鼠會穿過去，不搶焦點
    class Panel : Form
    {
        public List<Row> Rows = new List<Row>(); public float U = 9; public Art Art;
        public Panel()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; Opacity = 0.96; Text = "BoardPeek panel";
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x20 | 0x80 | 0x8 | 0x80000 | 0x08000000; return c; } }
        protected override void OnPaint(PaintEventArgs e) { if (Rows.Count > 0) Painter.Draw(e.Graphics, Rows, U, Art.Get); }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        public void Present(List<Row> rows, Rectangle game)
        {
            Rows = rows; U = game.Height * 0.0095f;
            Size s = Painter.Measure(rows, U);
            var b = new Rectangle(game.X + (game.Width - s.Width) / 2, game.Y + (int)(game.Height * 0.012), s.Width, s.Height);
            if (Bounds != b) Bounds = b;
            if (!Visible) Show();
            Win.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            Invalidate();
        }
    }

    // 調整位置：拖動方框對準左側 8 個頭像
    class Adjuster : Form
    {
        Point down; Rectangle start; int mode;
        readonly Action<Rectangle> done;
        public Adjuster(Rectangle r, Action<Rectangle> ok)
        {
            done = ok; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; Bounds = r; Opacity = 0.6; BackColor = Color.FromArgb(24, 27, 38); DoubleBuffered = true; KeyPreview = true; ResizeRedraw = true;
            KeyDown += (s, e) =>
            {
                int n = e.Shift ? 10 : 1;
                if (e.KeyCode == Keys.Enter) { done(Bounds); Close(); }
                else if (e.KeyCode == Keys.Escape) Close();
                else if (e.KeyCode == Keys.Up) Top -= n; else if (e.KeyCode == Keys.Down) Top += n;
                else if (e.KeyCode == Keys.Left) Left -= n; else if (e.KeyCode == Keys.Right) Left += n;
            };
            MouseDoubleClick += (s, e) => { done(Bounds); Close(); };
            MouseDown += (s, e) => { down = Cursor.Position; start = Bounds; mode = Mode(e.Location); };
            MouseMove += (s, e) =>
            {
                int m = e.Button == MouseButtons.Left ? mode : Mode(e.Location);
                Cursor = m == 0 ? Cursors.SizeAll : m == 3 ? Cursors.SizeNWSE : m == 1 ? Cursors.SizeWE : Cursors.SizeNS;
                if (e.Button != MouseButtons.Left) return;
                int dx = Cursor.Position.X - down.X, dy = Cursor.Position.Y - down.Y;
                Bounds = mode == 0 ? new Rectangle(start.X + dx, start.Y + dy, start.Width, start.Height)
                    : new Rectangle(start.X, start.Y, Math.Max(40, start.Width + ((mode & 1) != 0 ? dx : 0)), Math.Max(160, start.Height + ((mode & 2) != 0 ? dy : 0)));
            };
        }
        int Mode(Point p) { return (p.X > Width - 14 ? 1 : 0) | (p.Y > Height - 14 ? 2 : 0); }
        protected override void OnPaint(PaintEventArgs e)
        {
            using (var p = new Pen(Color.FromArgb(246, 196, 72), 2)) using (var f = new Font(App.FontName, Math.Max(12, Width / 6), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                for (int i = 0; i < 8; i++)
                {
                    var r = new RectangleF(1, i * Height / 8f + 1, Width - 3, Height / 8f - 2);
                    e.Graphics.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
                    e.Graphics.DrawString((i + 1).ToString(), f, Brushes.White, r, c);
                }
        }
    }

    // 主視窗：一打開就看得到目前狀態
    class MainWindow : Form
    {
        public readonly Label Status = new Label();
        public readonly Button Demo = new Button(), Adjust = new Button(), Reset = new Button(), Folder = new Button(), UpdateButton = new Button(), Duo = new Button();
        public MainWindow(Icon icon)
        {
            float k; using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            Func<double, int> d = v => (int)(v * k);
            Text = "BoardPeek 對手陣容 " + Updater.Current; Icon = icon; StartPosition = FormStartPosition.CenterScreen; AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; ClientSize = new Size(d(440), d(316));
            BackColor = Color.FromArgb(24, 27, 38); ForeColor = Color.FromArgb(244, 240, 228); Font = new Font(App.FontName, d(14), GraphicsUnit.Pixel);
            Status.SetBounds(d(20), d(18), d(400), d(54)); Status.Font = new Font(App.FontName, d(18), FontStyle.Bold, GraphicsUnit.Pixel); Status.ForeColor = Color.FromArgb(246, 196, 72); Status.Text = "啟動中";
            var help = new Label { Text = "打過的對手，把滑鼠移到左側他的頭像上就會顯示陣容。\n這個視窗可以縮到最小，關掉就會停止。" };
            help.SetBounds(d(20), d(76), d(400), d(48));
            Controls.Add(Status); Controls.Add(help);
            Button[] all = { Demo, Adjust, Reset, Folder }; string[] text = { "看範例畫面", "調整頭像位置", "位置還原預設值", "選擇爐石資料夾" };
            for (int i = 0; i < 4; i++)
            {
                all[i].Text = text[i]; all[i].SetBounds(d(20 + i % 2 * 205), d(140 + i / 2 * 54), d(195), d(42));
                all[i].FlatStyle = FlatStyle.Flat; all[i].BackColor = Color.FromArgb(52, 58, 80); all[i].FlatAppearance.BorderColor = Color.FromArgb(96, 102, 124);
                Controls.Add(all[i]);
            }
            Duo.Text = "雙人小結（打完一場雙人就能看）"; Duo.Enabled = false; Duo.SetBounds(d(20), d(248), d(400), d(42));
            Duo.FlatStyle = FlatStyle.Flat; Duo.BackColor = Color.FromArgb(52, 58, 80); Duo.FlatAppearance.BorderColor = Color.FromArgb(96, 102, 124); Controls.Add(Duo);
            UpdateButton.SetBounds(d(20), d(306), d(400), d(46)); UpdateButton.FlatStyle = FlatStyle.Flat; UpdateButton.Visible = false;
            UpdateButton.BackColor = Color.FromArgb(246, 196, 72); UpdateButton.ForeColor = Color.FromArgb(24, 27, 38); UpdateButton.Font = new Font(App.FontName, d(16), FontStyle.Bold, GraphicsUnit.Pixel);
            Controls.Add(UpdateButton);
            grown = d(370);
        }
        readonly int grown;
        public void Offer(string version)
        {
            ClientSize = new Size(ClientSize.Width, grown);
            UpdateButton.Text = "有新版 " + version + "，按這裡更新"; UpdateButton.Enabled = true; UpdateButton.Visible = true;
        }
    }

    // 更新：只從 GitHub 發佈頁拿，按了按鈕才會下載和更換
    static class Updater
    {
        const string Base = "https://github.com/GwinL/boardpeek/releases/";
        public static string Current { get { return typeof(App).Assembly.GetName().Version.ToString(3); } }
        static string ExePath { get { return Application.ExecutablePath; } }

        static byte[] Get(string url)
        {
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.UserAgent = "BoardPeek/" + Current; q.Timeout = 15000; q.ReadWriteTimeout = 30000;
            using (var r = q.GetResponse()) using (var s = r.GetResponseStream()) using (var m = new MemoryStream()) { s.CopyTo(m); return m.ToArray(); }
        }
        // version.txt 第一行是版本，第二行是檔案指紋（SHA-256）
        public static bool Check(out string version, out string hash)
        {
            version = hash = "";
            var lines = Encoding.UTF8.GetString(Get(Base + "latest/download/version.txt")).Split('\n');
            Version v;
            if (lines.Length < 2 || !Version.TryParse(lines[0].Trim(), out v)) return false;
            version = v.ToString(); hash = lines[1].Trim();
            return Regex.IsMatch(hash, "^[0-9A-Fa-f]{64}$") && v > new Version(Current);
        }
        // 下載、核對指紋、換掉自己。舊檔留成 .old，下次啟動才刪
        public static void Install(string version, string hash)
        {
            byte[] data = Get(Base + "download/v" + version + "/BoardPeek.exe");
            string got; using (var h = System.Security.Cryptography.SHA256.Create()) got = BitConverter.ToString(h.ComputeHash(data)).Replace("-", "");
            if (!got.Equals(hash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("下載的檔案不完整，請再試一次。");
            string fresh = ExePath + ".new", old = ExePath + ".old";
            File.WriteAllBytes(fresh, data);
            if (File.Exists(old)) File.Delete(old);
            File.Move(ExePath, old);
            try { File.Move(fresh, ExePath); } catch (Exception) { File.Move(old, ExePath); throw; }
        }
        public static void Restart() { Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false }); }
        public static void CleanUp() { try { File.Delete(ExePath + ".old"); File.Delete(ExePath + ".new"); } catch (Exception) { } }
    }

    // 雙人小結：誰比較拖
    static class DuoPainter
    {
        static readonly Color Back = Color.FromArgb(24, 27, 38), Ink = Color.FromArgb(244, 240, 228), Dim = Color.FromArgb(170, 176, 196), Grid = Color.FromArgb(52, 58, 80), Base = Color.FromArgb(120, 128, 152);
        public static readonly Color Mine = Color.FromArgb(57, 135, 229), Mate = Color.FromArgb(217, 89, 38);
        public const float W = 64, H = 58;
        static Font F(float px, bool bold) { return new Font(App.FontName, Math.Max(8, px), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }
        public static RectangleF Plot(float u) { return new RectangleF(7 * u, 32.5f * u, 53 * u, 15.5f * u); }
        const double Top = 3;

        public static string Headline(DuoSummary d)
        {
            int? v = d.Verdict;
            return v == null ? "回合太少，還看不出來" : v == 0 ? "兩個人差不多，沒有誰特別雷" : v < 0 ? "這場比較拖的是你" : "這場比較拖的是隊友";
        }
        public static void Draw(Graphics g, DuoSummary d, float u, Func<string, string> name, Func<string, Bitmap> art)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Back);
            using (var big = F(3.6f * u, true)) using (var mid = F(2 * u, false)) using (var small = F(1.7f * u, false)) using (var ink = new SolidBrush(Ink)) using (var dim = new SolidBrush(Dim))
            using (var right = new StringFormat { Alignment = StringAlignment.Far }) using (var center = new StringFormat { Alignment = StringAlignment.Center })
            {
                g.DrawString(d.Place > 0 ? "雙人英雄戰場，第 " + d.Place + " 名" : "雙人英雄戰場", mid, dim, 3 * u, 2 * u);
                g.DrawString(Headline(d), big, ink, 2.6f * u, 5 * u);
                Person(g, 3, "你", name(d.MyCard), d.MyAvg, Mine, d.MyCard, u, art);
                Person(g, 34, "隊友", name(d.MateCard), d.MateAvg, Mate, d.MateCard, u, art);

                g.DrawString("每回合分數", mid, dim, 3 * u, 27.2f * u);
                var r = Plot(u);
                for (int i = 0; i <= 3; i++)
                {
                    float y = r.Bottom - r.Height * i / 3;
                    using (var p = new Pen(i == 1 ? Base : Grid, Math.Max(1, u * (i == 1 ? 0.16f : 0.1f)))) g.DrawLine(p, r.X, y, r.Right, y);
                    g.DrawString(i.ToString(), small, dim, r.X - 1 * u, y - 1.2f * u, right);
                }
                float slot = r.Width / Math.Max(1, d.Rounds.Count), gap = Math.Max(2, u * 0.2f), bar = Math.Min(2.2f * u, (slot * 0.76f - gap) / 2);
                int step = d.Rounds.Count > 14 ? 2 : 1;
                for (int i = 0; i < d.Rounds.Count; i++)
                {
                    float cx = r.X + slot * (i + 0.5f);
                    Bar(g, d.Rounds[i].Mine, cx - gap / 2 - bar, bar, r, Mine, u); Bar(g, d.Rounds[i].Mate, cx + gap / 2, bar, r, Mate, u);
                    if (i % step == 0) g.DrawString(d.Rounds[i].Round.ToString(), small, dim, cx, r.Bottom + 0.5f * u, center);
                }
                g.DrawString("分數＝打掉的對手隊伍，加上自己剩下的手下。1 分約等於換掉一整隊。\n遇到強隊會偏低，傳牌輔助隊友也沒算進去，參考就好。", small, dim, new RectangleF(3 * u, 52 * u, 59 * u, 5.5f * u));
            }
        }
        static void Bar(Graphics g, double v, float x, float w, RectangleF r, Color c, float u)
        {
            if (v < 0) return; // 這回合沒上場
            float h = Math.Max(u * 0.25f, (float)(Math.Min(Top, v) / Top) * r.Height), y = r.Bottom - h, q = Math.Min(Math.Min(w / 2, h), 0.45f * u);
            using (var p = new GraphicsPath()) using (var b = new SolidBrush(c))
            {
                p.AddArc(x, y, q * 2, q * 2, 180, 90); p.AddArc(x + w - q * 2, y, q * 2, q * 2, 270, 90); p.AddLine(x + w, r.Bottom, x, r.Bottom); p.CloseFigure();
                g.FillPath(b, p);
            }
        }
        static void Person(Graphics g, float x, string who, string hero, double avg, Color c, string card, float u, Func<string, Bitmap> art)
        {
            using (var path = new GraphicsPath()) { var box = new RectangleF(x * u, 13.5f * u, 9 * u, 9 * u); path.AddEllipse(box); Painter.Picture(g, path, box, art(card)); using (var p = new Pen(c, 0.5f * u)) g.DrawPath(p, path); }
            using (var f = F(2.2f * u, true)) using (var f2 = F(1.8f * u, false)) using (var f3 = F(4.4f * u, true)) using (var ink = new SolidBrush(Ink)) using (var dim = new SolidBrush(Dim)) using (var key = new SolidBrush(c))
            using (var one = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.FillRectangle(key, (x + 10.4f) * u, 14 * u, 1.4f * u, 1.4f * u);
                g.DrawString(who, f, ink, (x + 12.2f) * u, 13.1f * u);
                g.DrawString(hero, f2, dim, new RectangleF((x + 16.8f) * u, 13.4f * u, 11.5f * u, 2.8f * u), one);
                g.DrawString(avg.ToString("0.0#", CultureInfo.InvariantCulture), f3, ink, (x + 9.8f) * u, 16.2f * u);
                g.DrawString("平均分", f2, dim, (x + 20.4f) * u, 18.9f * u);
            }
        }
    }

    class DuoWindow : Form
    {
        readonly DuoSummary d; readonly Func<string, string> name; readonly Art art; readonly float u; readonly bool quiet;
        readonly ToolTip tip = new ToolTip(); int over = -1;
        readonly System.Windows.Forms.Timer redraw = new System.Windows.Forms.Timer { Interval = 700 };
        public DuoWindow(DuoSummary s, Func<string, string> names, Art a, Icon icon, Rectangle screen, bool auto)
        {
            d = s; name = names; art = a; quiet = auto; u = Math.Max(8, Math.Min(screen.Height * 0.0105f, 16));
            Text = "BoardPeek 雙人小結"; Icon = icon; FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false; TopMost = true; ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true; ClientSize = new Size((int)(DuoPainter.W * u), (int)(DuoPainter.H * u)); StartPosition = FormStartPosition.Manual;
            Location = new Point(screen.X + (screen.Width - Width) / 2, screen.Y + (screen.Height - Height) / 2);
            redraw.Tick += (o, e) => Invalidate(); redraw.Start(); FormClosed += (o, e) => { redraw.Stop(); tip.Dispose(); };
            MouseMove += (o, e) =>
            {
                var r = DuoPainter.Plot(u); int i = r.Contains(e.Location) ? (int)((e.X - r.X) / (r.Width / d.Rounds.Count)) : -1;
                if (i == over || i >= d.Rounds.Count) return;
                over = i;
                if (i < 0) tip.Hide(this);
                else tip.Show("第 " + d.Rounds[i].Round + " 回合\n你：" + Say(d.Rounds[i].Mine) + "\n隊友：" + Say(d.Rounds[i].Mate), this, e.X + 14, e.Y + 14);
            };
        }
        static string Say(double v) { return v < 0 ? "沒上場" : v.ToString("0.0#", CultureInfo.InvariantCulture) + " 分"; }
        protected override bool ShowWithoutActivation { get { return quiet; } }
        protected override void OnPaint(PaintEventArgs e) { DuoPainter.Draw(e.Graphics, d, u, name, art.Get); }
        protected override void OnPaintBackground(PaintEventArgs e) { }
    }

    // 桌面捷徑：第一次執行時建立；程式換了資料夾才會重建。使用者自己刪掉就不再放回去
    static class Shortcut
    {
        static string Mark { get { return Path.Combine(App.Home, "shortcut.txt"); } }
        public static void Ensure()
        {
            string exe = Application.ExecutablePath;
            if (exe.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            {
                App.Note("從暫存資料夾執行，不建立捷徑");
                MessageBox.Show("看起來是直接從壓縮檔裡執行的。\n\n請先把 BoardPeek.zip 解壓縮到固定的資料夾再打開，桌面捷徑和自動更新才能用。", "BoardPeek");
                return;
            }
            if (File.Exists(Mark) && File.ReadAllText(Mark).Trim().Equals(exe, StringComparison.OrdinalIgnoreCase)) return;
            Create(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "BoardPeek.lnk"), exe);
            File.WriteAllText(Mark, exe);
            App.Note("已建立桌面捷徑");
        }
        public static void Create(string link, string exe)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            object lnk = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
            Action<string, string> set = (k, v) => lnk.GetType().InvokeMember(k, BindingFlags.SetProperty, null, lnk, new object[] { v });
            set("TargetPath", exe); set("WorkingDirectory", Path.GetDirectoryName(exe)); set("Description", "爐石英雄戰場：看對手上次的陣容");
            lnk.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }
        public static string TargetOf(string link)
        {
            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            object lnk = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
            return (string)lnk.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, lnk, null);
        }
    }

    static class GameFiles
    {
        public static string LogConfig { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blizzard", "Hearthstone", "log.config"); } }
        static readonly string[] Power = { "LogLevel=1", "FilePrinting=True", "ConsolePrinting=False", "ScreenPrinting=False", "Verbose=True" };
        static string Text(string f) { return File.Exists(f) ? File.ReadAllText(f) : null; }

        static bool Needs(string f, string section, params string[] pairs)
        {
            string old = Text(f);
            return !string.Equals(old, Ini.Upsert(old, section, pairs));
        }
        static void Write(string f, string section, params string[] pairs)
        {
            string old = Text(f), now = Ini.Upsert(old, section, pairs);
            if (old == now) return;
            Directory.CreateDirectory(Path.GetDirectoryName(f));
            if (old != null && !File.Exists(f + ".boardpeek-backup")) File.Copy(f, f + ".boardpeek-backup");
            File.WriteAllText(f, now, new UTF8Encoding(false));
        }
        public static bool NeedsLog() { return Needs(LogConfig, "Power", Power); }
        public static void FixLog() { Write(LogConfig, "Power", Power); }
        // 遊戲預設把日誌限制在約 10MB，長局會寫到一半就停，所以要放寬
        public static bool NeedsSize(string dir) { return Needs(Path.Combine(dir, "client.config"), "Log", "FileSizeLimit.Int=-1"); }
        public static void FixSize(string dir) { Write(Path.Combine(dir, "client.config"), "Log", "FileSizeLimit.Int=-1"); }

        public static string InstallDir()
        {
            foreach (var p in Process.GetProcessesByName("Hearthstone"))
            {
                string f = Win.PathOf((uint)p.Id);
                if (f != "") return Path.GetDirectoryName(f);
            }
            var tries = new List<string>();
            try { tries.Add(File.ReadAllText(Path.Combine(App.Home, "game-folder.txt")).Trim()); } catch (Exception) { }
            foreach (string k in new[] { @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone" })
                try { tries.Add(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + k, "InstallLocation", "") as string); } catch (Exception) { }
            tries.Add(@"C:\Program Files (x86)\Hearthstone");
            return tries.FirstOrDefault(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "Hearthstone.exe")));
        }
        public static string LatestPowerLog(string dir)
        {
            string logs = Path.Combine(dir, "Logs");
            if (!Directory.Exists(logs)) return null;
            var all = Directory.GetDirectories(logs).Select(d => Path.Combine(d, "Power.log")).Concat(new[] { Path.Combine(logs, "Power.log") }).Where(File.Exists);
            return all.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
        }
    }

    class App : ApplicationContext
    {
        public static string Home, FontName = "Microsoft JhengHei UI";
        readonly LogParser log = new LogParser();
        readonly object gate = new object();
        readonly MainWindow window;
        readonly Panel panel = new Panel();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 60 };
        readonly Art art; Strip strip; Adjuster adjuster;
        string install, logPath, error; string lastKey = ""; volatile bool quit; DateTime statusAt; string lastStatus = ""; DateTime demoUntil;
        Rectangle lastGame = Rectangle.Empty;

        App()
        {
            art = new Art(Path.Combine(Home, "art")); panel.Art = art; strip = Strip.Load();
            log.Recorded += s => { art.Get(s.HeroCardId); foreach (var m in s.Minions) art.Get(m.CardId); }; // 先把圖抓好
            window = new MainWindow(MakeIcon());
            window.Demo.Click += (s, e) => Demo();
            window.Adjust.Click += (s, e) => Adjust();
            window.Reset.Click += (s, e) => { strip = new Strip(); strip.Save(); };
            window.Duo.Click += (s, e) => ShowDuo(false);
            window.Folder.Click += (s, e) => PickFolder();
            window.UpdateButton.Click += (s, e) => ApplyUpdate();
            window.FormClosed += (s, e) => { quit = true; ExitThread(); };
            window.Show(); // 先讓視窗出現，再做其他事
            App.Note("視窗已開啟");
            try { Shortcut.Ensure(); } catch (Exception x) { App.Note("桌面捷徑沒有建立：" + x.Message); }
            Setup();
            new Thread(ReadLoop) { IsBackground = true }.Start();
            new Thread(UpdateLoop) { IsBackground = true }.Start();
            timer.Tick += (s, e) => { try { Tick(); } catch (Exception x) { Fail(x); } };
            timer.Start();
        }
        static Icon MakeIcon()
        {
            var b = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Color.Transparent);
                using (var k = new SolidBrush(Color.FromArgb(24, 27, 38))) g.FillEllipse(k, 1, 1, 30, 30);
                using (var p = new Pen(Color.FromArgb(246, 196, 72), 3)) { g.DrawEllipse(p, 3, 3, 26, 26); g.DrawEllipse(p, 11, 11, 10, 10); }
            }
            return Icon.FromHandle(b.GetHicon());
        }

        void Fail(Exception x) { if (error != x.Message) { error = x.Message; App.Note(x.ToString()); } }

        // 發生什麼事都寫進 boardpeek.log，出問題時有得查
        static readonly object noteGate = new object();
        public static void Note(string s)
        {
            try { lock (noteGate) File.AppendAllText(Path.Combine(Home, "boardpeek.log"), DateTime.Now.ToString("MM-dd HH:mm:ss ") + s + "\r\n"); }
            catch (Exception) { }
        }

        void Setup()
        {
            install = GameFiles.InstallDir();
            bool size = false, need = false;
            try { need = GameFiles.NeedsLog(); size = install != null && GameFiles.NeedsSize(install); } catch (Exception x) { error = x.Message; }
            if (need || size)
            {
                var a = MessageBox.Show("要打開爐石的對局記錄功能，才看得到對手陣容。\n\n會改這些設定檔（原檔會先備份）：\n" + (need ? "• " + GameFiles.LogConfig + "\n" : "") + (size ? "• " + Path.Combine(install, "client.config") + "\n" : "") + "\n可以幫你改嗎？", "BoardPeek 第一次設定", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (a == DialogResult.Yes)
                {
                    try
                    {
                        if (need) GameFiles.FixLog();
                        if (size) GameFiles.FixSize(install);
                        MessageBox.Show("設定好了。\n\n如果爐石正開著，請完全關掉再重開一次。", "BoardPeek");
                    }
                    catch (Exception x) { MessageBox.Show("設定沒有完成：" + x.Message + "\n\n把這個畫面截圖給 Claude 看。", "BoardPeek"); }
                }
            }
            App.Note("爐石資料夾：" + (install ?? "沒找到") + "，需要改設定：" + (need || size));
        }
        void PickFolder()
        {
            using (var d = new FolderBrowserDialog { Description = "選擇裡面有 Hearthstone.exe 的資料夾" })
            {
                if (d.ShowDialog() != DialogResult.OK) return;
                if (!File.Exists(Path.Combine(d.SelectedPath, "Hearthstone.exe"))) { MessageBox.Show("這個資料夾裡沒有 Hearthstone.exe，請再選一次。", "BoardPeek"); return; }
                File.WriteAllText(Path.Combine(Home, "game-folder.txt"), d.SelectedPath);
                Setup();
            }
        }
        string Status()
        {
            if (error != null) return "發生問題：" + (error.Length > 60 ? error.Substring(0, 60) : error);
            if (install == null) return "還沒找到爐石。請先開爐石，或按「選擇爐石資料夾」。";
            if (logPath == null) return "找到爐石了，還沒有對局記錄。請重開爐石。";
            lock (gate)
            {
                if (log.Truncated) return "爐石的記錄檔滿了，請關掉爐石再重開。";
                if (!log.InBattlegrounds || log.Finished) return "準備好了，等你進英雄戰場。";
                int n = log.Leaderboard().SelectMany(x => x).Count(r => !r.Me && log.Get(r.PlayerId) != null);
                return (log.Duos ? "雙人" : "單人") + "英雄戰場進行中，已記下 " + n + " 位對手。";
            }
        }

        volatile string newVersion = "", newHash = "";
        // 啟動時查一次，之後每 6 小時查一次。沒網路就安靜跳過
        void UpdateLoop()
        {
            Updater.CleanUp();
            while (!quit)
            {
                try
                {
                    string v, h;
                    if (Updater.Check(out v, out h) && v != newVersion)
                    {
                        newVersion = v; newHash = h; App.Note("有新版 " + v);
                        window.BeginInvoke((Action)(() => window.Offer(v)));
                    }
                }
                catch (Exception x) { App.Note("這次沒查到更新：" + x.Message); }
                Thread.Sleep(TimeSpan.FromHours(6));
            }
        }
        void ApplyUpdate()
        {
            window.UpdateButton.Enabled = false; window.UpdateButton.Text = "更新中";
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Updater.Install(newVersion, newHash);
                    App.Note("已換成 " + newVersion + "，重新啟動");
                    window.BeginInvoke((Action)(() => { Updater.Restart(); window.Close(); }));
                }
                catch (Exception x)
                {
                    App.Note("更新失敗：" + x);
                    window.BeginInvoke((Action)(() => { window.Offer(newVersion); MessageBox.Show("這次沒有更新成功，目前的版本可以繼續用。\n\n" + x.Message, "BoardPeek"); }));
                }
            });
        }

        int duoSeen; DuoWindow duo;
        void CheckDuo()
        {
            bool has, now; 
            if (!Monitor.TryEnter(gate, 20)) return;
            try { has = log.LastDuo != null; now = log.DuoGames != duoSeen; duoSeen = log.DuoGames; } finally { Monitor.Exit(gate); }
            if (has && !window.Duo.Enabled) { window.Duo.Enabled = true; window.Duo.Text = "看上一場雙人小結"; }
            if (now) { App.Note("雙人對局結束，顯示小結"); ShowDuo(true); }
        }
        void ShowDuo(bool auto)
        {
            DuoSummary d; var names = new Dictionary<string, string>();
            lock (gate) { d = log.LastDuo; if (d == null) return; foreach (var c in new[] { d.MyCard, d.MateCard }) names[c] = log.NameOf(c); }
            if (duo != null && !duo.IsDisposed) duo.Close();
            duo = new DuoWindow(d, c => names[c], art, window.Icon, AnyArea(), auto);
            duo.Show();
        }

        void ReadLoop()
        {
            bool fresh = false; Tail tail = null; DateTime look = DateTime.MinValue;
            while (!quit)
            {
                try
                {
                    if (DateTime.UtcNow - look > TimeSpan.FromSeconds(3))
                    {
                        look = DateTime.UtcNow;
                        string d = GameFiles.InstallDir();
                        if (d != null) install = d;
                        string f = install == null ? null : GameFiles.LatestPowerLog(install);
                        if (f != null && (tail == null || tail.Path != f)) { tail = new Tail(f); fresh = true; logPath = f; lock (gate) log.Truncated = false; }
                    }
                    if (tail != null) lock (gate) { tail.Read(log.Line); if (fresh) { fresh = false; duoSeen = log.DuoGames; } } // 補讀舊記錄時不跳小結
                }
                catch (IOException) { }
                catch (Exception x) { Fail(x); }
                Thread.Sleep(150);
            }
        }

        void Tick()
        {
            if (DateTime.UtcNow - statusAt > TimeSpan.FromSeconds(1))
            {
                statusAt = DateTime.UtcNow; string now = Status();
                if (now != lastStatus) { lastStatus = now; window.Status.Text = now; App.Note(now); }
                CheckDuo();
            }
            if (DateTime.UtcNow < demoUntil) { if (art.Changed) { art.Changed = false; panel.Invalidate(); } return; }
            Rectangle game = GameArea();
            int cell = -1; List<HeroRow> who = null;
            if (!game.IsEmpty && adjuster == null)
            {
                Win.POINT c; Win.GetCursorPos(out c);
                Rectangle s = strip.On(game);
                if (s.Contains(c.X, c.Y) && Monitor.TryEnter(gate, 30))
                    try
                    {
                        if (log.InBattlegrounds && !log.Finished && log.Turn > 0)
                        {
                            var board = log.Leaderboard(); int cells = log.Duos ? 4 : 8;
                            cell = Math.Min(cells - 1, (c.Y - s.Y) * cells / s.Height);
                            if (cell < board.Count && !board[cell].Any(r => r.Me)) who = board[cell];
                            if (who != null)
                            {
                                string key = log.Turn + "|" + string.Join(",", who.Select(r => r.PlayerId + ":" + (log.Get(r.PlayerId) == null ? 0 : log.Get(r.PlayerId).Round)).ToArray()) + game;
                                if (key != lastKey || art.Changed) { art.Changed = false; lastKey = key; panel.Present(who.Select(r => MakeRow(log, r)).ToList(), game); }
                                return;
                            }
                        }
                    }
                    finally { Monitor.Exit(gate); }
            }
            if (panel.Visible) panel.Hide();
            lastKey = "";
        }
        public static Row MakeRow(LogParser log, HeroRow r)
        {
            Snapshot s = log.Get(r.PlayerId);
            string name = log.NameOf(r.CardId);
            var row = new Row { HeroCard = r.CardId, HeroName = name == "" ? "對手" : name, Note = "還沒打過" };
            if (s == null) return row;
            int ago = log.Round - s.Round;
            row.Note = "第 " + s.Round + " 回合" + (ago <= 0 ? "（這回合）" : "（" + ago + " 回合前）") + (s.Minions.Count == 0 ? "　場上沒有手下" : "");
            row.Minions = s.Minions; row.Names = s.Minions.Select(m => log.NameOf(m.CardId)).ToList();
            return row;
        }
        Rectangle GameArea()
        {
            IntPtr h = Win.GetForegroundWindow(); uint pid;
            if (h == IntPtr.Zero) return Rectangle.Empty;
            Win.GetWindowThreadProcessId(h, out pid);
            try { using (var p = Process.GetProcessById((int)pid)) if (!p.ProcessName.Equals("Hearthstone", StringComparison.OrdinalIgnoreCase)) return Rectangle.Empty; }
            catch (Exception) { return Rectangle.Empty; }
            Rectangle r = Win.Client(h);
            if (r.Height < 200) return Rectangle.Empty;
            return lastGame = r;
        }
        Rectangle AnyArea()
        {
            foreach (var p in Process.GetProcessesByName("Hearthstone"))
                if (p.MainWindowHandle != IntPtr.Zero) { var r = Win.Client(p.MainWindowHandle); if (r.Height >= 200) return r; }
            return lastGame.IsEmpty ? Screen.PrimaryScreen.Bounds : lastGame;
        }
        void Adjust()
        {
            if (adjuster != null) return;
            Rectangle g = AnyArea();
            MessageBox.Show("會出現一個 8 格的方框。\n\n• 拖動方框，對準左側 8 個頭像\n• 拖右下角可以改大小\n• 連點兩下存檔，按 Esc 取消", "調整頭像位置");
            adjuster = new Adjuster(strip.On(g), r => { strip.From(r, g); strip.Save(); });
            adjuster.FormClosed += (s, e) => adjuster = null;
            adjuster.Show(); adjuster.Activate();
        }
        void Demo()
        {
            demoUntil = DateTime.UtcNow.AddSeconds(8);
            panel.Present(DemoRows(), AnyArea());
        }
        public static List<Row> DemoRows()
        {
            var m = new List<Minion> {
                new Minion { CardId = "BGS_061", Atk = 6, Health = 4, Golden = true }, new Minion { CardId = "BG21_015", Atk = 25, Health = 37, Shield = true },
                new Minion { CardId = "BG25_001", Atk = 14, Health = 7, Taunt = true, Reborn = true }, new Minion { CardId = "BGS_004", Atk = 102, Health = 103 } };
            return new List<Row> { new Row { HeroCard = "TB_BaconShop_HERO_15", HeroName = "範例對手", Note = "第 6 回合（2 回合前）", Minions = m, Names = new List<string> { "範例一", "範例二", "範例三", "範例四" } } };
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
            Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoardPeek");
            Directory.CreateDirectory(Home);
            try { if (!Win.SetProcessDpiAwarenessContext(new IntPtr(-4))) Win.SetProcessDPIAware(); } catch (EntryPointNotFoundException) { Win.SetProcessDPIAware(); }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Note("啟動 " + Updater.Current + "，" + Environment.OSVersion + "，.NET " + Environment.Version);
            Application.ThreadException += (s, e) => Crash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash(e.ExceptionObject as Exception);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            try
            {
                CloseOlder();
                Application.EnableVisualStyles();
                Application.Run(new App());
                Note("正常結束");
            }
            catch (Exception x) { Crash(x); return 1; }
            return 0;
        }
        // 發佈前的自動檢查：確認每一段程式在真的 Windows 上都載得起來，並試畫一次
        static int SelfTest()
        {
            try
            {
                foreach (var t in typeof(App).Assembly.GetTypes())
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Cast<MethodBase>().Concat(t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)))
                        if (!m.IsAbstract && !m.ContainsGenericParameters && (m.Attributes & MethodAttributes.PinvokeImpl) == 0 && m.GetMethodBody() != null)
                            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
                var size = Painter.Measure(DemoRows(), 10);
                using (var b = new Bitmap(size.Width, size.Height)) using (var g = Graphics.FromImage(b)) Painter.Draw(g, DemoRows(), 10, x => null);
                var duo = new DuoSummary { MyCard = "a", MateCard = "b", Place = 2 };
                for (int i = 1; i < 9; i++) duo.Rounds.Add(new DuoRound { Round = i, Mine = i % 3, Mate = i == 4 ? -1 : 0.5 });
                using (var b = new Bitmap(700, 700)) using (var g = Graphics.FromImage(b)) DuoPainter.Draw(g, duo, 10, x => x, x => null);
                string link = Path.GetFullPath("selftest.lnk"), exe = Application.ExecutablePath;
                Shortcut.Create(link, exe);
                if (!File.Exists(link) || !Shortcut.TargetOf(link).Equals(exe, StringComparison.OrdinalIgnoreCase)) throw new Exception("捷徑指到的位置不對");
                return 0;
            }
            catch (Exception x) { File.WriteAllText("selftest-error.txt", x.ToString()); return 1; }
        }
        // 已經有一個在跑（包括舊版）就關掉它，換這個
        static void CloseOlder()
        {
            int me = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("BoardPeek"))
                if (p.Id != me) try { p.Kill(); p.WaitForExit(3000); Note("關掉先前開著的 BoardPeek"); } catch (Exception x) { Note("關不掉舊的：" + x.Message); }
        }
        static void Crash(Exception x)
        {
            Note("當掉：" + x);
            MessageBox.Show("BoardPeek 出錯了：\n" + (x == null ? "" : x.Message) + "\n\n把這個畫面截圖給 Claude 看。", "BoardPeek", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
