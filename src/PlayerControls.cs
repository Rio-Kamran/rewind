using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Rewind
{
    /// <summary>
    /// The black area the clip plays in. Frames arrive on the player's video thread and go
    /// straight to the screen with GDI's StretchDIBits (no Bitmap, no copy, no UI thread); the
    /// newest frame is kept so a repaint (another window passing over) can draw it again.
    /// </summary>
    internal sealed class VideoSurface : Control
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public int Compression;
            public int SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public int ClrUsed;
            public int ClrImportant;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")]
        private static extern int StretchDIBits(IntPtr hdc, int xDest, int yDest, int wDest, int hDest, int xSrc, int ySrc, int wSrc, int hSrc,
            byte[] bits, ref BitmapInfoHeader info, int usage, int rop);

        private const int ColorOnColor = 3;
        private const int SrcCopy = 0x00CC0020;
        private readonly object _gate = new object();
        private IntPtr _hwnd;
        private Size _client;
        private byte[] _frame;
        private int _frameWidth, _frameHeight;
        private int _videoWidth = 16, _videoHeight = 9;

        public VideoSurface()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            BackColor = Color.Black;
        }

        /// <summary>The clip's own shape, for the black bars before the first frame lands.</summary>
        public void SetVideoShape(int width, int height)
        {
            lock (_gate)
            {
                if (width > 0 && height > 0) { _videoWidth = width; _videoHeight = height; }
            }
        }

        /// <summary>Drops the remembered frame (a different clip is coming).</summary>
        public void Clear()
        {
            lock (_gate) _frame = null;
            Invalidate();
        }

        /// <summary>Called from the video thread: draw this frame now and keep it for repaints.</summary>
        public void Present(byte[] bgra, int width, int height)
        {
            IntPtr hwnd;
            lock (_gate)
            {
                // The buffer is reused by the player two frames later; a repaint in between draws a newer frame, which is fine.
                _frame = bgra;
                _frameWidth = width;
                _frameHeight = height;
                hwnd = _hwnd;
            }
            if (hwnd == IntPtr.Zero) return;
            var hdc = GetDC(hwnd);
            if (hdc == IntPtr.Zero) return;
            try { Draw(hdc, false); }
            finally { ReleaseDC(hwnd, hdc); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            lock (_gate) { _hwnd = Handle; _client = ClientSize; }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            lock (_gate) _hwnd = IntPtr.Zero;
            base.OnHandleDestroyed(e);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            lock (_gate) _client = ClientSize;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var hdc = e.Graphics.GetHdc();
            try { Draw(hdc, true); }
            finally { e.Graphics.ReleaseHdc(hdc); }
        }

        private void Draw(IntPtr hdc, bool bars)
        {
            lock (_gate)
            {
                var shapeW = _frame != null ? _frameWidth : _videoWidth;
                var shapeH = _frame != null ? _frameHeight : _videoHeight;
                var target = PlayerPlan.Place(shapeW, shapeH, _client.Width, _client.Height);
                if (bars || _frame == null)
                {
                    using (var g = Graphics.FromHdc(hdc))
                    {
                        g.FillRectangle(Brushes.Black, 0, 0, _client.Width, target.Top);
                        g.FillRectangle(Brushes.Black, 0, target.Bottom, _client.Width, _client.Height - target.Bottom);
                        g.FillRectangle(Brushes.Black, 0, target.Top, target.Left, target.Height);
                        g.FillRectangle(Brushes.Black, target.Right, target.Top, _client.Width - target.Right, target.Height);
                        if (_frame == null) g.FillRectangle(Brushes.Black, target);
                    }
                }
                if (_frame == null || target.IsEmpty) return;
                var header = new BitmapInfoHeader
                {
                    Size = Marshal.SizeOf(typeof(BitmapInfoHeader)),
                    Width = _frameWidth,
                    Height = -_frameHeight, // negative = top row first, as ffmpeg writes it
                    Planes = 1,
                    BitCount = 32
                };
                // 1:1 is the normal case (frames are decoded at the window's size). While a resize
                // waits for the new decode the frame is stretched with the fast mode: HALFTONE took
                // 65 ms a frame at 2382x1340 (measured 2026-11-28) and made playback ~2 fps.
                if (target.Width != _frameWidth || target.Height != _frameHeight) SetStretchBltMode(hdc, ColorOnColor);
                StretchDIBits(hdc, target.X, target.Y, target.Width, target.Height, 0, 0, _frameWidth, _frameHeight, _frame, ref header, 0, SrcCopy);
            }
        }
    }

    /// <summary>
    /// The thin red-and-grey bar under the picture: shows how far in the clip is, and a click or
    /// drag anywhere on it scrubs. Scrub fires while dragging (debounced by the form), Committed on release.
    /// </summary>
    internal sealed class SeekBar : Control
    {
        private double _duration;
        private double _position;
        private bool _hover;
        private bool _dragging;

        /// <summary>Raised while the mouse is down, with the time under it.</summary>
        public event Action<double> Scrub;
        /// <summary>Raised on release, with the time under it.</summary>
        public event Action<double> Committed;
        public event Action ScrubStarted;

        public SeekBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = 22;
            Cursor = Cursors.Hand;
        }

        public bool Dragging
        {
            get { return _dragging; }
        }

        public double Duration
        {
            get { return _duration; }
            set { _duration = Math.Max(0, value); Invalidate(); }
        }

        public double Position
        {
            get { return _position; }
            set
            {
                var clamped = Math.Max(0, Math.Min(_duration, value));
                if (Math.Abs(clamped - _position) < 1e-4) return;
                _position = clamped;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(24, 24, 24));
            const int pad = 10;
            var trackHeight = _hover || _dragging ? 6 : 4;
            var width = Math.Max(1, Width - 2 * pad);
            var y = (Height - trackHeight) / 2;
            var played = _duration > 0 ? (int)Math.Round(width * _position / _duration) : 0;
            using (var rest = new SolidBrush(Color.FromArgb(80, 80, 80)))
                g.FillRectangle(rest, pad, y, width, trackHeight);
            using (var done = new SolidBrush(Color.FromArgb(225, 45, 45)))
            {
                g.FillRectangle(done, pad, y, played, trackHeight);
                if (_hover || _dragging) g.FillEllipse(done, pad + played - 7, Height / 2 - 7, 14, 14);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _duration <= 0) return;
            _dragging = true;
            Capture = true;
            var started = ScrubStarted;
            if (started != null) started();
            ScrubTo(e.X, Scrub);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging && (e.Button & MouseButtons.Left) != 0) ScrubTo(e.X, Scrub);
        }

        /// <summary>Alt+Tab, the Win key or another window can take the mouse mid-drag; no MouseUp follows, so end the drag here.</summary>
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!_dragging) return;
            _dragging = false;
            Invalidate();
            var committed = Committed;
            if (committed != null) committed(_position);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging) return;
            _dragging = false; // first, so the capture change below doesn't commit a second time
            Capture = false;
            ScrubTo(e.X, Committed);
        }

        private void ScrubTo(int x, Action<double> handler)
        {
            const int pad = 10;
            var fraction = Math.Max(0, Math.Min(1, (x - pad) / (double)Math.Max(1, Width - 2 * pad)));
            Position = fraction * _duration;
            if (handler != null) handler(_position);
        }
    }
}
