// Scroll Saver (desktop)
// Scrolls any window with the mouse wheel and saves the text it sees to a .txt file.
//
// How it reads text:
//   "Exact text"  - asks Windows accessibility (UI Automation) for the real text.
//                   Works in browsers and browser-based apps (Discord, WhatsApp,
//                   Claude, Slack ...) and most normal Windows apps.
//   "Read screen" - takes a picture of the area and reads it with Windows' built-in
//                   OCR. Works on anything visible, but can misread characters.
//   "Auto"        - uses exact text when the app provides it, otherwise reads the screen.
//
// Build with build.ps1 (uses the C# compiler that ships with Windows, so C# 5 only).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace ScrollSaver
{
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public MOUSEINPUT mi; }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        // which app owns whatever is showing at this point on screen
        public static uint AppAt(POINT p, out IntPtr top)
        {
            top = GetAncestor(WindowFromPoint(p), 2);
            uint pid;
            GetWindowThreadProcessId(top, out pid);
            return pid;
        }
    }

    class Line
    {
        public string Text;
        public string Key; // what lines are compared by
        public Line(string text, string key) { Text = text; Key = key; }
    }

    class MergeResult
    {
        public List<Line> Lines;
        public int Added;
        public bool Gap;
    }

    // ---- joining what is on screen now with what was captured before -------
    static class Joiner
    {
        const int MIN_OVERLAP = 4;   // lines that must line up to trust a join
        const int WINDOW = 200;      // how many lines to compare
        const double FUZZY = 0.75;   // share of those that must match
        public const string GAP_TEXT = "[... possible gap: the window jumped here ...]";

        static bool Eq(Line a, Line b, bool fuzzy)
        {
            if (a.Key == b.Key) return true;
            if (!fuzzy) return false;
            int la = a.Key.Length, lb = b.Key.Length;
            int mn = Math.Min(la, lb), mx = Math.Max(la, lb);
            if (mn < 5) return false;
            int allowed = Math.Max(1, mx / 6);
            if (mx - mn > allowed) return false;
            return Distance(a.Key, b.Key, allowed) <= allowed;
        }

        // edit distance, giving up early once it is clearly above "limit"
        static int Distance(string a, string b, int limit)
        {
            int n = a.Length, m = b.Length;
            int[] prev = new int[m + 1], cur = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;
            for (int i = 1; i <= n; i++)
            {
                cur[0] = i;
                int rowMin = cur[0];
                for (int j = 1; j <= m; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    int v = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + cost);
                    cur[j] = v;
                    if (v < rowMin) rowMin = v;
                }
                if (rowMin > limit) return limit + 1;
                int[] t = prev; prev = cur; cur = t;
            }
            return prev[m];
        }

        // Compare snap[i...] with acc[k...]. In fuzzy mode a line that exists on
        // only one side (OCR sometimes drops or invents a line) is stepped over.
        static void Score(List<Line> snap, int i, List<Line> acc, int k, bool fuzzy,
                          out int overlap, out double ratio, out int consumed)
        {
            int n = snap.Count, m = acc.Count;
            overlap = Math.Min(n - i, m - k);
            int w = Math.Min(overlap, WINDOW);
            if (w <= 0) { ratio = 0; consumed = 0; return; }
            int hit = 0, j = 0, p = k, steps = 0;
            while (steps < w && i + j < n && p < m)
            {
                if (Eq(snap[i + j], acc[p], fuzzy)) { hit++; j++; p++; }
                else if (fuzzy && p + 1 < m && Eq(snap[i + j], acc[p + 1], fuzzy)) { hit++; j++; p += 2; }
                else if (fuzzy && i + j + 1 < n && Eq(snap[i + j + 1], acc[p], fuzzy)) { j++; }
                else { j++; p++; }
                steps++;
            }
            ratio = (double)hit / w;
            int restOfSnap = (n - i) - j;
            consumed = Math.Min(m - k, (p - k) + restOfSnap);
        }

        // "acc" is everything so far, "snap" is on screen now. We are moving towards
        // the start of acc, so snap normally looks like [new lines][lines we have].
        public static MergeResult Merge(List<Line> acc, List<Line> snap, bool fuzzy)
        {
            int n = snap.Count, m = acc.Count;
            MergeResult res = new MergeResult();
            if (n == 0) { res.Lines = acc; return res; }
            if (m == 0) { res.Lines = new List<Line>(snap); res.Added = n; return res; }

            int bestI = -1, bestK = 0, bestConsumed = 0;
            double bestRatio = 0;
            int overlap, consumed; double ratio;

            // 1. snap starts at or before the start of acc (the normal case)
            int need = Math.Min(MIN_OVERLAP, Math.Min(n, m));
            for (int i = 0; i < n; i++)
            {
                Score(snap, i, acc, 0, fuzzy, out overlap, out ratio, out consumed);
                if (overlap < need) break;
                if (ratio >= 0.999) { bestI = i; bestK = 0; bestRatio = 1; bestConsumed = consumed; break; }
                if (ratio >= FUZZY && ratio > bestRatio) { bestI = i; bestK = 0; bestRatio = ratio; bestConsumed = consumed; }
            }

            // 2. snap sits inside what we already have (the window bounced back)
            if (bestI < 0)
            {
                int limit = Math.Min(m - 1, fuzzy ? 400 : 5000);
                int need2 = Math.Min(MIN_OVERLAP, n);
                for (int k = 1; k <= limit; k++)
                {
                    Score(snap, 0, acc, k, fuzzy, out overlap, out ratio, out consumed);
                    if (overlap < need2) break;
                    if (ratio >= 0.999) { bestI = 0; bestK = k; bestRatio = 1; bestConsumed = consumed; break; }
                    if (ratio >= FUZZY && ratio > bestRatio) { bestI = 0; bestK = k; bestRatio = ratio; bestConsumed = consumed; }
                }
            }

            // 3. a very small but exact overlap
            if (bestI < 0)
            {
                for (int i = Math.Max(0, n - MIN_OVERLAP + 1); i <= n - 2; i++)
                {
                    Score(snap, i, acc, 0, fuzzy, out overlap, out ratio, out consumed);
                    if (overlap >= 2 && ratio >= 0.999) { bestI = i; bestK = 0; bestRatio = 1; bestConsumed = consumed; break; }
                }
            }

            if (bestI < 0)
            {
                List<Line> all = new List<Line>(n + m + 1);
                all.AddRange(snap);
                all.Add(new Line(GAP_TEXT, "\u0001gap"));
                all.AddRange(acc);
                res.Lines = all; res.Added = n; res.Gap = true;
                return res;
            }

            if (bestI == 0 && bestRatio >= 0.999 && n <= m - bestK) { res.Lines = acc; return res; }

            // Where the two disagree, trust what is on screen now.
            List<Line> merged = new List<Line>(m + n);
            for (int k = 0; k < bestK; k++) merged.Add(acc[k]);
            merged.AddRange(snap);
            for (int k = bestK + bestConsumed; k < m; k++) merged.Add(acc[k]);
            res.Lines = merged;
            res.Added = Math.Max(0, merged.Count - m);
            return res;
        }
    }

    // ---- reading text from the screen --------------------------------------
    class Reader
    {
        readonly int myPid = Process.GetCurrentProcess().Id;
        global::Windows.Media.Ocr.OcrEngine ocr;
        bool ocrTried;
        public string LastOcrError;

        public bool OcrAvailable
        {
            get
            {
                if (!ocrTried)
                {
                    ocrTried = true;
                    try
                    {
                        ocr = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
                        if (ocr == null)
                        {
                            foreach (global::Windows.Globalization.Language lang in global::Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages)
                            {
                                ocr = global::Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(lang);
                                if (ocr != null) break;
                            }
                        }
                    }
                    catch { ocr = null; }
                }
                return ocr != null;
            }
        }

        static T Await<T>(global::Windows.Foundation.IAsyncOperation<T> op)
        {
            // runs on the worker thread, so simply wait for Windows to finish
            while (op.Status == global::Windows.Foundation.AsyncStatus.Started) Thread.Sleep(4);
            if (op.Status == global::Windows.Foundation.AsyncStatus.Error) throw op.ErrorCode;
            return op.GetResults();
        }

        public static Bitmap Grab(Rectangle rg)
        {
            Bitmap bmp = new Bitmap(rg.Width, rg.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(rg.Location, Point.Empty, rg.Size);
            return bmp;
        }

        // A tiny thumbnail used to tell whether the window actually moved.
        public static byte[] Signature(Bitmap bmp)
        {
            using (Bitmap small = new Bitmap(32, 32, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(bmp, new Rectangle(0, 0, 32, 32));
                }
                BitmapData d = small.LockBits(new Rectangle(0, 0, 32, 32), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                byte[] buf = new byte[d.Stride * 32];
                Marshal.Copy(d.Scan0, buf, 0, buf.Length);
                small.UnlockBits(d);
                return buf;
            }
        }

        public static bool Differs(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return true;
            long sum = 0;
            for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
            return (double)sum / a.Length > 1.0;
        }

        // ---- exact text through Windows accessibility ----
        class Item { public string Text; public double L, T, R, B; }

        static bool Covers(System.Windows.Rect r, Rectangle rg)
        {
            if (r.IsEmpty) return false;
            double l = Math.Max(r.Left, rg.Left), t = Math.Max(r.Top, rg.Top);
            double rr = Math.Min(r.Right, rg.Right), b = Math.Min(r.Bottom, rg.Bottom);
            if (rr <= l || b <= t) return false;
            return (rr - l) * (b - t) >= 0.9 * rg.Width * rg.Height;
        }

        public List<Line> ReadExact(Rectangle rg)
        {
            List<Line> result = new List<Line>();
            try
            {
                System.Windows.Point pt = new System.Windows.Point(rg.Left + rg.Width / 2.0, rg.Top + rg.Height / 2.0);
                AutomationElement el = AutomationElement.FromPoint(pt);
                if (el == null || el.Current.ProcessId == myPid) return result;

                // climb to the smallest element that covers the whole area
                TreeWalker walker = TreeWalker.RawViewWalker;
                AutomationElement container = el;
                for (int depth = 0; depth < 80; depth++)
                {
                    if (Covers(container.Current.BoundingRectangle, rg)) break;
                    AutomationElement parent = walker.GetParent(container);
                    if (parent == null || Automation.Compare(parent, AutomationElement.RootElement)) break;
                    container = parent;
                }

                Condition cond = new AndCondition(
                    new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image)),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
                CacheRequest cr = new CacheRequest();
                cr.Add(AutomationElement.NameProperty);
                cr.Add(AutomationElement.BoundingRectangleProperty);
                cr.Add(AutomationElement.ControlTypeProperty);
                cr.TreeFilter = Automation.RawViewCondition;
                cr.AutomationElementMode = AutomationElementMode.None;
                AutomationElementCollection found;
                using (cr.Activate()) { found = container.FindAll(TreeScope.Subtree, cond); }

                List<Item> items = new List<Item>();
                foreach (AutomationElement e in found)
                {
                    string name = e.Cached.Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    System.Windows.Rect r = e.Cached.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;
                    if (r.Bottom <= rg.Top + 1 || r.Top >= rg.Bottom - 1) continue;
                    if (r.Right <= rg.Left || r.Left >= rg.Right) continue;
                    // pictures only count when they are an emoji-sized label
                    if (e.Cached.ControlType == ControlType.Image && name.Trim().Length > 8) continue;
                    Item it = new Item();
                    it.Text = name; it.L = r.Left; it.T = r.Top; it.R = r.Right; it.B = r.Bottom;
                    items.Add(it);
                }

                // pieces that share a row (a name next to a time, a link inside a sentence) become one line
                List<StringBuilder> rows = new List<StringBuilder>();
                List<double> tops = new List<double>();
                Item prev = null; StringBuilder cur = null;
                foreach (Item it in items)
                {
                    bool same = false;
                    if (prev != null)
                    {
                        double ov = Math.Min(prev.B, it.B) - Math.Max(prev.T, it.T);
                        same = ov >= 0.5 * Math.Min(prev.B - prev.T, it.B - it.T);
                    }
                    if (!same) { cur = new StringBuilder(it.Text); rows.Add(cur); tops.Add(it.T); }
                    else
                    {
                        bool spaceBefore = cur.Length > 0 && char.IsWhiteSpace(cur[cur.Length - 1]);
                        bool spaceAfter = char.IsWhiteSpace(it.Text[0]);
                        if (!spaceBefore && !spaceAfter && (it.L - prev.R > 2 || it.L < prev.L)) cur.Append(' ');
                        cur.Append(it.Text);
                    }
                    prev = it;
                }

                // some chats keep their rows newest-first internally; put them top to bottom
                int backwards = 0;
                for (int i = 1; i < tops.Count; i++) if (tops[i] < tops[i - 1] - 2) backwards++;
                if (tops.Count > 2 && backwards > tops.Count / 2) rows.Reverse();

                foreach (StringBuilder sb in rows)
                {
                    string[] parts = sb.ToString().Replace("\r", "").Split('\n');
                    foreach (string part in parts)
                    {
                        string t = part.Trim();
                        if (t.Length > 0) result.Add(new Line(t, t));
                    }
                }
            }
            catch { /* the window changed under us; the next look will try again */ }
            return result;
        }

        // ---- reading the picture with Windows OCR ----
        class OcrRow { public string Text; public double L, T, B; }

        static string OcrKey(string text)
        {
            StringBuilder sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                if (!char.IsLetterOrDigit(ch)) continue;
                char c = char.ToLowerInvariant(ch);
                if (c == 'l' || c == '1') c = 'i';   // characters OCR mixes up
                else if (c == '0') c = 'o';
                sb.Append(c);
                if (sb.Length >= 160) break;
            }
            return sb.Length > 0 ? sb.ToString() : text.Trim();
        }

        // Windows OCR reliably reads a lone "ok" as "0k" (zero-k).
        static string FixCommonMisreads(string text)
        {
            if (text.IndexOf("0k", StringComparison.OrdinalIgnoreCase) < 0) return text;
            return System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\w])0([kK])(?![\w])",
                delegate(System.Text.RegularExpressions.Match m) { return (m.Groups[1].Value == "K" ? "O" : "o") + m.Groups[1].Value; });
        }

        public List<Line> ReadOcr(Bitmap shot)
        {
            List<Line> result = new List<Line>();
            if (!OcrAvailable) return result;
            int maxDim = (int)global::Windows.Media.Ocr.OcrEngine.MaxImageDimension;
            double dpiScale;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = g.DpiX / 96.0;
            // small text reads much better when enlarged first
            double s = dpiScale < 1.5 ? 2.0 : (dpiScale < 2.0 ? 1.5 : 1.0);
            if (shot.Width * s > maxDim || shot.Height * s > maxDim) s = Math.Min(1.0, Math.Min((double)maxDim / shot.Width, (double)maxDim / shot.Height));

            Bitmap src = shot; bool ownSrc = false;
            if (Math.Abs(s - 1.0) > 0.001)
            {
                src = new Bitmap((int)(shot.Width * s), (int)(shot.Height * s), PixelFormat.Format32bppRgb);
                ownSrc = true;
                using (Graphics g = Graphics.FromImage(src))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(shot, new Rectangle(0, 0, src.Width, src.Height));
                }
            }
            try
            {
                {
                    // hand the raw pixels to Windows
                    BitmapData bd = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    byte[] pixels = new byte[bd.Stride * src.Height];
                    Marshal.Copy(bd.Scan0, pixels, 0, pixels.Length);
                    src.UnlockBits(bd);
                    for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255; // fully opaque
                    global::Windows.Storage.Streams.DataWriter writer = new global::Windows.Storage.Streams.DataWriter();
                    writer.WriteBytes(pixels);
                    global::Windows.Storage.Streams.IBuffer buffer = writer.DetachBuffer();
                    global::Windows.Graphics.Imaging.SoftwareBitmap sb = global::Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(
                        buffer, global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, src.Width, src.Height,
                        global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
                    global::Windows.Media.Ocr.OcrResult res = Await(ocr.RecognizeAsync(sb));
                    sb.Dispose();

                    List<OcrRow> rows = new List<OcrRow>();
                    foreach (global::Windows.Media.Ocr.OcrLine ln in res.Lines)
                    {
                        double l = double.MaxValue, t = double.MaxValue, b = double.MinValue;
                        foreach (global::Windows.Media.Ocr.OcrWord w in ln.Words)
                        {
                            global::Windows.Foundation.Rect r = w.BoundingRect;
                            if (r.X < l) l = r.X;
                            if (r.Y < t) t = r.Y;
                            if (r.Y + r.Height > b) b = r.Y + r.Height;
                        }
                        if (b < t) continue;
                        // a line cut off by the top or bottom edge gets misread, so leave it for the next look
                        if (t < 3 * s || b > src.Height - 3 * s) continue;
                        OcrRow row = new OcrRow();
                        row.Text = ln.Text; row.L = l; row.T = t; row.B = b;
                        rows.Add(row);
                    }

                    // top to bottom; pieces on the same row are joined left to right
                    rows = rows.OrderBy(delegate(OcrRow r) { return r.T; }).ToList();
                    List<List<OcrRow>> groups = new List<List<OcrRow>>();
                    foreach (OcrRow row in rows)
                    {
                        List<OcrRow> last = groups.Count > 0 ? groups[groups.Count - 1] : null;
                        if (last != null)
                        {
                            OcrRow a = last[0];
                            double ov = Math.Min(a.B, row.B) - Math.Max(a.T, row.T);
                            if (ov >= 0.6 * Math.Min(a.B - a.T, row.B - row.T)) { last.Add(row); continue; }
                        }
                        List<OcrRow> g2 = new List<OcrRow>(); g2.Add(row); groups.Add(g2);
                    }
                    foreach (List<OcrRow> grp in groups)
                    {
                        string text = string.Join("  ", grp.OrderBy(delegate(OcrRow r) { return r.L; }).Select(delegate(OcrRow r) { return r.Text.Trim(); }).ToArray()).Trim();
                        text = FixCommonMisreads(text);
                        if (text.Length > 0) result.Add(new Line(text, OcrKey(text)));
                    }
                }
            }
            catch (Exception ex) { LastOcrError = ex.Message; }
            finally { if (ownSrc) src.Dispose(); }
            return result;
        }
    }

    // ---- dragging a box around the messages --------------------------------
    class RegionPicker : Form
    {
        Point start; Rectangle sel; bool dragging;
        public Rectangle Result = Rectangle.Empty;

        public RegionPicker()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = SystemInformation.VirtualScreen;
            TopMost = true; ShowInTaskbar = false;
            BackColor = Color.Black; Opacity = 0.45;
            Cursor = Cursors.Cross; DoubleBuffered = true; KeyPreview = true;
        }

        protected override void OnMouseDown(MouseEventArgs e) { dragging = true; start = e.Location; sel = Rectangle.Empty; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            sel = Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y));
            Invalidate();
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            dragging = false;
            if (sel.Width >= 60 && sel.Height >= 60)
            {
                Result = new Rectangle(sel.X + Left, sel.Y + Top, sel.Width, sel.Height);
                DialogResult = DialogResult.OK; Close();
            }
            else { sel = Rectangle.Empty; Invalidate(); }
        }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle scr = Screen.FromPoint(Cursor.Position).Bounds;
            using (Font f = new Font("Segoe UI", 20f, FontStyle.Bold))
            {
                string msg = "Drag a box around the messages.   Esc cancels.";
                SizeF sz = e.Graphics.MeasureString(msg, f);
                e.Graphics.DrawString(msg, f, Brushes.White, scr.Left - Left + (scr.Width - sz.Width) / 2, scr.Top - Top + 30);
            }
            if (sel.Width > 0 && sel.Height > 0)
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(150, 200, 255))) e.Graphics.FillRectangle(b, sel);
                using (Pen p = new Pen(Color.White, 2)) e.Graphics.DrawRectangle(p, sel);
            }
        }
    }

    // ---- a thin outline around the chosen area ------------------------------
    class Bar : Form
    {
        public Bar()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false; TopMost = true;
            BackColor = Color.FromArgb(78, 161, 255);
            MinimumSize = new Size(1, 1);
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x08000000; return cp; } // tool window, never takes focus
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Native.SetWindowDisplayAffinity(Handle, 0x11); } catch { } // keep it out of screen grabs
        }
    }

    class Outline : IDisposable
    {
        readonly Bar[] bars = new Bar[4];
        public void Show(Rectangle rg)
        {
            const int T = 3;
            Rectangle[] r = new Rectangle[]
            {
                new Rectangle(rg.Left - T, rg.Top - T, rg.Width + 2 * T, T),
                new Rectangle(rg.Left - T, rg.Bottom, rg.Width + 2 * T, T),
                new Rectangle(rg.Left - T, rg.Top, T, rg.Height),
                new Rectangle(rg.Right, rg.Top, T, rg.Height)
            };
            for (int i = 0; i < 4; i++)
            {
                if (bars[i] == null) bars[i] = new Bar();
                bars[i].Bounds = r[i];
                if (!bars[i].Visible) bars[i].Show();
                bars[i].Bounds = r[i];
            }
        }
        public void Dispose() { foreach (Bar b in bars) if (b != null) b.Dispose(); }
    }

    class Options
    {
        public Rectangle Region = Rectangle.Empty;
        public string Method, Dir, Speed, Out, LogPath;
        public bool Start, Exit;
        public IntPtr Hwnd = IntPtr.Zero; // only run if this window is the one under the area

        public static Options Parse(string[] args)
        {
            Options o = new Options();
            foreach (string raw in args)
            {
                string a = raw.TrimStart('-', '/');
                string key = a, val = "";
                int eq = a.IndexOf('=');
                if (eq > 0) { key = a.Substring(0, eq); val = a.Substring(eq + 1); }
                switch (key.ToLowerInvariant())
                {
                    case "region":
                        string[] p = val.Split(',');
                        if (p.Length == 4) o.Region = new Rectangle(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3]));
                        break;
                    case "method": o.Method = val.ToLowerInvariant(); break;
                    case "dir": o.Dir = val.ToLowerInvariant(); break;
                    case "speed": o.Speed = val.ToLowerInvariant(); break;
                    case "out": o.Out = val; break;
                    case "log": o.LogPath = val; break;
                    case "hwnd": o.Hwnd = new IntPtr(long.Parse(val)); break;
                    case "start": o.Start = true; break;
                    case "exit": o.Exit = true; break;
                }
            }
            return o;
        }
    }

    // ---- the window ----------------------------------------------------------
    class MainForm : Form
    {
        const int END_WAIT_MS = 7000;      // nothing new and nothing moving for this long = finished
        const int NO_NEW_MS = 45000;       // nothing new for this long even though the picture changes = finished
        static readonly int[] DELAYS = new int[] { 1800, 1100, 600 };

        readonly Options opt;
        readonly Reader reader = new Reader();
        Label lblCount, lblStatus, lblHint;
        Button btnSelect, btnStart;
        ComboBox cmbDir, cmbSpeed, cmbMethod;
        LinkLabel lnkFile, lnkFolder;
        Outline outline;
        Rectangle region = Rectangle.Empty;
        Thread worker;
        volatile bool stopRequested;
        volatile bool running;
        string outPath;

        public MainForm(Options options)
        {
            opt = options;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(312, 236);
            Text = "Scroll Saver";
            Font = new Font("Segoe UI", 9F);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - 380, wa.Top + 60);

            lblCount = new Label(); lblCount.SetBounds(12, 8, 288, 34); lblCount.Font = new Font("Segoe UI", 16F, FontStyle.Bold); lblCount.Text = "0 lines";
            lblStatus = new Label(); lblStatus.SetBounds(12, 44, 288, 52); lblStatus.Text = "Open the chat you want to save. Press Select area, then drag a box around the messages.";
            btnSelect = new Button(); btnSelect.SetBounds(12, 100, 140, 34); btnSelect.Text = "1. Select area";
            btnStart = new Button(); btnStart.SetBounds(160, 100, 140, 34); btnStart.Text = "2. Start"; btnStart.Enabled = false;

            cmbDir = MakeCombo(12, 146, 92, new string[] { "Scroll up", "Scroll down" });
            cmbSpeed = MakeCombo(110, 146, 92, new string[] { "Slow", "Normal", "Fast" });
            cmbMethod = MakeCombo(208, 146, 92, new string[] { "Auto", "Exact text", "Read screen" });
            cmbSpeed.SelectedIndex = 1;

            lnkFile = new LinkLabel(); lnkFile.SetBounds(12, 180, 130, 20); lnkFile.Text = "Open saved file"; lnkFile.Visible = false;
            lnkFolder = new LinkLabel(); lnkFolder.SetBounds(160, 180, 130, 20); lnkFolder.Text = "Show in folder"; lnkFolder.Visible = false;
            lblHint = new Label(); lblHint.SetBounds(12, 206, 288, 22); lblHint.ForeColor = SystemColors.GrayText; lblHint.Text = "Esc stops it. Keep the chat visible while it runs.";

            Controls.AddRange(new Control[] { lblCount, lblStatus, btnSelect, btnStart, cmbDir, cmbSpeed, cmbMethod, lnkFile, lnkFolder, lblHint });
            ResumeLayout(false);

            btnSelect.Click += delegate { SelectArea(); };
            btnStart.Click += delegate { if (running) stopRequested = true; else StartRun(); };
            lnkFile.LinkClicked += delegate { try { if (outPath != null) Process.Start(outPath); } catch { } };
            lnkFolder.LinkClicked += delegate { try { if (outPath != null) Process.Start("explorer.exe", "/select,\"" + outPath + "\""); } catch { } };

            if (opt.Dir == "down") cmbDir.SelectedIndex = 1;
            if (opt.Speed == "slow") cmbSpeed.SelectedIndex = 0; else if (opt.Speed == "fast") cmbSpeed.SelectedIndex = 2;
            if (opt.Method == "text") cmbMethod.SelectedIndex = 1; else if (opt.Method == "ocr") cmbMethod.SelectedIndex = 2;
        }

        ComboBox MakeCombo(int x, int y, int w, string[] items)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.SetBounds(x, y, w, 24);
            c.Items.AddRange(items);
            c.SelectedIndex = 0;
            return c;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // by now the window has its real (scaled) size, so it can be kept fully on screen
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 24, wa.Top + 60);
            // Windows Forms scales plain labels twice on high-DPI screens, so place them by hand
            float f = CurrentAutoScaleDimensions.Width / 96f;
            Place(lblStatus, f, 12, 44, 288, 52);
            Place(lnkFile, f, 12, 180, 130, 20);
            Place(lnkFolder, f, 160, 180, 130, 20);
            Place(lblHint, f, 12, 206, 288, 22);
        }

        static void Place(Control c, float f, int x, int y, int w, int h)
        {
            c.SetBounds((int)(x * f), (int)(y * f), (int)(w * f), (int)(h * f));
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!opt.Region.IsEmpty) { SetRegion(opt.Region); if (opt.Start) StartRun(); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            stopRequested = true;
            if (worker != null && worker.IsAlive) worker.Join(4000);
            if (outline != null) outline.Dispose();
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && running) stopRequested = true; // the Esc hotkey
            base.WndProc(ref m);
        }

        void SelectArea()
        {
            if (running) return;
            Hide();
            if (outline != null) { outline.Dispose(); outline = null; }
            Thread.Sleep(150);
            Rectangle picked = Rectangle.Empty;
            using (RegionPicker picker = new RegionPicker())
            {
                if (picker.ShowDialog() == DialogResult.OK) picked = picker.Result;
            }
            Show();
            if (!picked.IsEmpty) SetRegion(picked);
            else if (!region.IsEmpty) SetRegion(region);
        }

        void SetRegion(Rectangle rg)
        {
            region = rg;
            if (outline == null) outline = new Outline();
            outline.Show(rg);
            MoveAwayFrom(rg);
            btnStart.Enabled = true;
            lblStatus.Text = "Area chosen (outlined in blue). Press Start.";
            Activate();
        }

        // Park this window where it does not sit on top of the middle of the area.
        void MoveAwayFrom(Rectangle rg)
        {
            Rectangle wa = Screen.FromRectangle(rg).WorkingArea;
            Size sz = Size;
            Point[] spots = new Point[]
            {
                new Point(rg.Right + 12, rg.Top),
                new Point(rg.Left - sz.Width - 12, rg.Top),
                new Point(rg.Left, rg.Bottom + 12),
                new Point(rg.Left, rg.Top - sz.Height - 12)
            };
            foreach (Point p in spots)
            {
                Rectangle r = new Rectangle(p, sz);
                if (wa.Contains(r)) { Location = p; return; }
            }
            // no free space: use the corner of the screen furthest from the middle of the area
            Point c = new Point(rg.Left + rg.Width / 2, rg.Top + rg.Height / 2);
            int x = c.X < wa.Left + wa.Width / 2 ? wa.Right - sz.Width - 8 : wa.Left + 8;
            int y = c.Y < wa.Top + wa.Height / 2 ? wa.Bottom - sz.Height - 8 : wa.Top + 8;
            Location = new Point(x, y);
        }

        void StartRun()
        {
            if (running || region.IsEmpty) return;
            running = true; stopRequested = false;
            btnStart.Text = "Stop (Esc)"; btnSelect.Enabled = false;
            cmbDir.Enabled = cmbSpeed.Enabled = cmbMethod.Enabled = false;
            lnkFile.Visible = lnkFolder.Visible = false;
            try { Native.SetWindowDisplayAffinity(Handle, 0x11); } catch { } // keep this window out of the screen grabs
            Native.RegisterHotKey(Handle, 1, 0, 0x1B);
            Rectangle rg = region;
            bool down = cmbDir.SelectedIndex == 1;
            int delay = DELAYS[cmbSpeed.SelectedIndex];
            int method = cmbMethod.SelectedIndex;
            worker = new Thread(delegate() { Work(rg, down, delay, method); });
            worker.IsBackground = true;
            worker.Start();
        }

        void Finished(string message, int count, bool saved)
        {
            running = false;
            Native.UnregisterHotKey(Handle, 1);
            try { Native.SetWindowDisplayAffinity(Handle, 0); } catch { }
            btnStart.Text = "2. Start"; btnSelect.Enabled = true;
            cmbDir.Enabled = cmbSpeed.Enabled = cmbMethod.Enabled = true;
            lblCount.Text = count.ToString("N0") + (count == 1 ? " line" : " lines");
            lblStatus.Text = message;
            lnkFile.Visible = lnkFolder.Visible = saved;
            Activate();
            if (opt.Exit) Close();
        }

        void Post(string status, int count)
        {
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (!running) return;
                    lblStatus.Text = status;
                    lblCount.Text = count.ToString("N0") + (count == 1 ? " line" : " lines");
                });
            }
            catch { }
        }

        // --log=file writes one line per look, for working out what went wrong
        void Log(string s)
        {
            if (string.IsNullOrEmpty(opt.LogPath)) return;
            try { File.AppendAllText(opt.LogPath, s + "\r\n"); } catch { }
        }

        // ---- the scroll loop (runs on its own thread) ----
        static void Wheel(int direction, int notches) // +1 = up, -1 = down
        {
            for (int i = 0; i < notches; i++)
            {
                INPUT[] inp = new INPUT[1];
                inp[0].type = 0;
                inp[0].mi.dwFlags = 0x0800;
                inp[0].mi.mouseData = unchecked((uint)(direction * 120));
                Native.SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(30);
            }
        }

        static void ParkCursor(Rectangle rg)
        {
            POINT p;
            Rectangle inner = Rectangle.Inflate(rg, -rg.Width / 8, -rg.Height / 8);
            if (Native.GetCursorPos(out p) && inner.Contains(p.X, p.Y)) return;
            Native.SetCursorPos(rg.Left + rg.Width / 2, rg.Top + rg.Height / 2);
        }

        bool Nap(int ms)
        {
            int left = ms;
            while (left > 0 && !stopRequested) { Thread.Sleep(Math.Min(50, left)); left -= 50; }
            return !stopRequested;
        }

        static bool SameText(List<Line> a, List<Line> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i].Key != b[i].Key) return false;
            return true;
        }

        static int Letters(List<Line> lines)
        {
            int n = 0;
            foreach (Line l in lines) foreach (char c in l.Text) if (char.IsLetterOrDigit(c)) n++;
            return n;
        }

        void Work(Rectangle rg, bool down, int delay, int methodChoice)
        {
            List<Line> acc = new List<Line>();
            string message = "Stopped.";
            string title = "";
            bool useOcr = false;
            int gaps = 0;
            bool everMoved = false;
            try
            {
                Post("Getting ready...", 0);
                POINT c = new POINT(rg.Left + rg.Width / 2, rg.Top + rg.Height / 2);
                IntPtr top;
                uint targetApp = Native.AppAt(c, out top);
                if (opt.Hwnd != IntPtr.Zero && top != opt.Hwnd) { message = "A different window is in front of the one asked for. Nothing was scrolled."; return; }
                StringBuilder sbTitle = new StringBuilder(300);
                Native.GetWindowText(top, sbTitle, 300);
                title = sbTitle.ToString();
                Native.SetForegroundWindow(top);
                ParkCursor(rg);
                Nap(400);

                // pick how to read
                if (methodChoice == 2) useOcr = true;
                else if (methodChoice == 1) useOcr = false;
                else
                {
                    int ocrLetters = 0;
                    if (reader.OcrAvailable) { using (Bitmap b = Reader.Grab(rg)) ocrLetters = Letters(reader.ReadOcr(b)); }
                    useOcr = reader.OcrAvailable;
                    for (int attempt = 0; attempt < 4 && !stopRequested; attempt++)
                    {
                        List<Line> exact = reader.ReadExact(rg);
                        int n = Letters(exact);
                        if (n > 0 && n >= 0.6 * ocrLetters) { useOcr = false; break; }
                        if (!reader.OcrAvailable) { useOcr = false; }
                        Nap(600); // browsers switch accessibility on a moment after first being asked
                    }
                }
                if (useOcr && !reader.OcrAvailable) { message = "Windows has no OCR language installed, so the screen cannot be read. Try \"Exact text\"."; return; }

                // Do not scroll until the first screenful can actually be read, otherwise
                // whatever is showing right now would be lost. Apps can take a few seconds
                // to start handing over their text.
                if (!useOcr)
                {
                    bool ready = false;
                    for (int attempt = 0; attempt < 10 && !stopRequested; attempt++)
                    {
                        if (reader.ReadExact(rg).Count > 0) { ready = true; break; }
                        Nap(500);
                    }
                    if (stopRequested) return;
                    if (!ready)
                    {
                        if (methodChoice == 0 && reader.OcrAvailable) useOcr = true;
                        else { message = "This app does not share its text. Choose \"Read screen\" instead and try again."; return; }
                    }
                }
                string how = useOcr ? "reading the screen" : "copying exact text";

                outPath = opt.Out;
                if (string.IsNullOrEmpty(outPath))
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Scroll Saver");
                    Directory.CreateDirectory(dir);
                    string name = title;
                    foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, ' ');
                    name = name.Trim();
                    if (name.Length > 60) name = name.Substring(0, 60).Trim();
                    if (name.Length == 0) name = "Saved text";
                    outPath = Path.Combine(dir, name + " " + DateTime.Now.ToString("yyyy-MM-dd HHmmss") + ".txt");
                }

                double dpiScale;
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpiScale = g.DpiX / 96.0;
                int notches = Math.Max(1, Math.Min(6, (int)Math.Round(rg.Height / (300.0 * dpiScale))));
                int sign = down ? -1 : 1;
                int retry = 0, tick = 0;
                long stillMs = 0, noNewMs = 0, lastLook = -1;
                byte[] lastSig = null;
                List<Line> lastSnap = null;
                Stopwatch clock = Stopwatch.StartNew();

                long coveredMs = 0;
                while (!stopRequested)
                {
                    // Only ever read and scroll the app we started on. If another window
                    // is sitting over the area, leave the mouse alone and wait for it to go.
                    IntPtr topNow;
                    if (Native.AppAt(c, out topNow) != targetApp)
                    {
                        if (coveredMs >= 60000) { message = "Stopped because another window stayed in front of the chat."; break; }
                        Post("Paused: another window is covering the chat. Bring the chat back to the front to carry on.", acc.Count);
                        Nap(500); coveredMs += 500;
                        lastLook = -1;
                        continue;
                    }
                    coveredMs = 0;

                    List<Line> snap; byte[] sig;
                    using (Bitmap shot = Reader.Grab(rg))
                    {
                        sig = Reader.Signature(shot);
                        snap = useOcr ? reader.ReadOcr(shot) : reader.ReadExact(rg);
                    }
                    // An empty or unchanged read right after the picture moved usually means the
                    // app has not finished updating. Give it a moment rather than scrolling past it.
                    bool movedNow = lastSig == null || Reader.Differs(sig, lastSig);
                    for (int again = 0; again < 3 && !stopRequested && lastSnap != null && movedNow
                         && (snap.Count == 0 || (!useOcr && SameText(snap, lastSnap))); again++)
                    {
                        Nap(350);
                        using (Bitmap shot = Reader.Grab(rg))
                        {
                            sig = Reader.Signature(shot);
                            snap = useOcr ? reader.ReadOcr(shot) : reader.ReadExact(rg);
                        }
                    }
                    lastSnap = new List<Line>(snap);
                    if (down) snap.Reverse();
                    long now = clock.ElapsedMilliseconds;
                    long sinceLast = lastLook < 0 ? 0 : now - lastLook;
                    lastLook = now;
                    bool moved = lastSig == null || Reader.Differs(sig, lastSig);
                    if (lastSig != null && moved) everMoved = true;
                    lastSig = sig;

                    MergeResult r = Joiner.Merge(acc, snap, useOcr);
                    Log("t=" + now + " look=" + snap.Count + " added=" + r.Added + " gap=" + r.Gap + " moved=" + moved + " notches=" + notches
                        + " retry=" + retry + " still=" + stillMs + " total=" + r.Lines.Count
                        + (snap.Count > 0 ? " first=[" + snap[0].Text + "] last=[" + snap[snap.Count - 1].Text + "]" : ""));
                    if (r.Gap && retry < 9)
                    {
                        // What is on screen does not join up with what we have. The app may still
                        // be drawing, or it jumped too far. Wait once, then step back a notch at a
                        // time towards the part we already have, and scroll more gently from here on.
                        if (Native.AppAt(c, out topNow) != targetApp) continue;
                        ParkCursor(rg);
                        if (retry > 0) Wheel(-sign, 1);
                        retry++;
                        notches = Math.Max(1, notches / 2);
                        Post("Checking nothing was skipped...", acc.Count);
                        if (!Nap(delay)) break;
                        continue;
                    }
                    retry = 0;
                    acc = r.Lines;
                    if (r.Gap) gaps++;

                    if (r.Added == 0 && !moved) stillMs += sinceLast; else stillMs = 0;
                    if (r.Added == 0) noNewMs += sinceLast; else noNewMs = 0;
                    if (stillMs >= END_WAIT_MS || noNewMs >= NO_NEW_MS)
                    {
                        message = everMoved
                            ? "Reached the " + (down ? "bottom" : "top") + "."
                            : "The window did not scroll. Make sure the chat is visible and not covered by another window, then try again.";
                        break;
                    }

                    // aim for roughly half of each look being new
                    if (tick > 0 && moved && snap.Count > 0)
                    {
                        if (r.Added > 0 && r.Added * 10 < snap.Count * 4) notches = Math.Min(8, notches + 1);
                        else if (r.Added * 10 > snap.Count * 7) notches = Math.Max(1, notches - 1);
                    }

                    Post((stillMs > 1500 ? "Waiting for more to load..." : "Scrolling " + (down ? "down" : "up") + ", " + how + "...")
                         + (gaps > 0 ? " (" + gaps + " possible gap" + (gaps > 1 ? "s" : "") + ")" : ""), acc.Count);

                    if (Native.AppAt(c, out topNow) != targetApp) continue; // something popped up just now
                    ParkCursor(rg);
                    Wheel(sign, notches);
                    tick++;
                    if (tick % 25 == 0) Save(acc, down, title, how);
                    if (!Nap(delay)) break;
                }
            }
            catch (Exception ex) { message = "Stopped: " + ex.Message; }
            finally
            {
                bool saved = false;
                int count = acc.Count;
                if (count > 0 && outPath != null)
                {
                    try { Save(acc, down, title, useOcr ? "reading the screen" : "copying exact text"); saved = true; message += " Saved."; }
                    catch (Exception ex) { message += " Could not save: " + ex.Message; }
                }
                if (gaps > 0) message += " " + gaps + " possible gap" + (gaps > 1 ? "s" : "") + " marked in the file.";
                string final = message;
                Log("finished: " + final);
                try { BeginInvoke((MethodInvoker)delegate { Finished(final, count, saved); }); } catch { }
            }
        }

        void Save(List<Line> acc, bool down, string title, string how)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Title: ").Append(title).Append("\r\n");
            sb.Append("Saved: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("\r\n");
            sb.Append("Lines: ").Append(acc.Count).Append("\r\n");
            sb.Append("How:   ").Append(how).Append("\r\n");
            sb.Append("----------------------------------------\r\n");
            if (down) { for (int i = acc.Count - 1; i >= 0; i--) sb.Append(acc[i].Text).Append("\r\n"); }
            else { for (int i = 0; i < acc.Count; i++) sb.Append(acc[i].Text).Append("\r\n"); }
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(true));
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // work in real screen pixels so the picked area, the mouse and the text positions all agree
            bool ok = false;
            try { ok = Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
            if (!ok) { try { Native.SetProcessDPIAware(); } catch { } }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(Options.Parse(args)));
        }
    }
}
