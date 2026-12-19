using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Prescience.Daemon
{
    // Displays the Prescience eye logo at the center of the screen, smoothly folds it shut like a
    // closing eyelid, and then invokes the completion callback (which locks the workstation).
    // Uses a per-pixel alpha layered window (UpdateLayeredWindow) for crisp anti-aliased edges.
    internal sealed class LockAnimationOverlay : IDisposable
    {
        private const int CanvasSize = 240;
        private const int DurationMs = 520;
        private const int FrameIntervalMs = 16; // ~60 fps

        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const int ULW_ALPHA = 0x00000002;
        private const int SW_SHOWNOACTIVATE = 4;

        private const float CircleKappa = 0.55228475f;

        private static readonly Color BgColor = Color.FromArgb(20, 32, 48);      // #142030
        private static readonly Color AccentColor = Color.FromArgb(56, 189, 248); // #38BDF8

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private sealed class LayeredWindow : NativeWindow
        {
            public LayeredWindow(Rectangle bounds)
            {
                var cp = new CreateParams
                {
                    Caption = string.Empty,
                    X = bounds.X,
                    Y = bounds.Y,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Style = WS_POPUP,
                    ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE
                };
                CreateHandle(cp);
            }
        }

        private readonly LayeredWindow _window;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly Rectangle _bounds;
        private readonly DateTime _startedAt;
        private readonly Action _onComplete;
        private bool _disposed;

        public LockAnimationOverlay(Action onComplete)
        {
            _onComplete = onComplete;
            Rectangle screen = Screen.PrimaryScreen.Bounds;
            _bounds = new Rectangle(
                screen.X + (screen.Width - CanvasSize) / 2,
                screen.Y + (screen.Height - CanvasSize) / 2,
                CanvasSize,
                CanvasSize);

            _window = new LayeredWindow(_bounds);
            _startedAt = DateTime.UtcNow;

            RenderFrame(0.0);
            ShowWindow(_window.Handle, SW_SHOWNOACTIVATE);

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = FrameIntervalMs;
            _timer.Tick += OnTick;
            _timer.Start();
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            double t = (DateTime.UtcNow - _startedAt).TotalMilliseconds / DurationMs;
            if (t >= 1.0)
            {
                RenderFrame(1.0);
                Action done = _onComplete;
                Dispose();
                if (done != null)
                {
                    done();
                }
                return;
            }

            RenderFrame(t);
        }

        private void RenderFrame(double t)
        {
            if (_disposed || _window.Handle == IntPtr.Zero)
            {
                return;
            }

            float globalAlpha;
            float scale;
            float openness;
            float lineFade = 1.0f;

            if (t < 0.22)
            {
                // Phase 1: gentle fade + scale in with eye open.
                float u = EaseOutCubic((float)(t / 0.22));
                globalAlpha = u;
                scale = 0.88f + 0.12f * u;
                openness = 1.0f;
            }
            else if (t < 0.34)
            {
                // Phase 2: brief beat so the logo reads clearly.
                globalAlpha = 1.0f;
                scale = 1.0f;
                openness = 1.0f;
            }
            else if (t < 0.88)
            {
                // Phase 3: fold shut like an eyelid closing.
                float u = EaseInOutCubic((float)((t - 0.34) / 0.54));
                globalAlpha = 1.0f;
                scale = 1.0f + 0.04f * (float)Math.Sin(u * Math.PI);
                openness = 1.0f - u;
            }
            else
            {
                // Phase 4: brief hold on closed eyelid line, tapering slightly before lock.
                float u = (float)((t - 0.88) / 0.12);
                globalAlpha = 1.0f;
                scale = 1.0f;
                openness = 0.0f;
                lineFade = 1.0f - 0.25f * u;
            }

            using (var bmp = new Bitmap(CanvasSize, CanvasSize, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);

                    float cx = CanvasSize / 2f;
                    float cy = CanvasSize / 2f;
                    float outerR = 76f * scale;
                    float outerRy = Math.Max(0f, outerR * openness);
                    float ringRx = outerR * 0.72f;
                    float ringRy = Math.Max(0f, ringRx * openness);
                    float irisR = outerR * 0.28f;

                    // Soft dark shadow halo behind the disc so the eye reads cleanly on light or dark wallpapers.
                    if (outerRy > 2f)
                    {
                        using (GraphicsPath haloPath = CreateEyePath(cx, cy, outerR + 10f, outerRy + 8f))
                        using (var haloBrush = new SolidBrush(Color.FromArgb(75, 0, 0, 0)))
                        {
                            g.FillPath(haloBrush, haloPath);
                        }
                    }

                    // Closing eyelid shape matching AppIcon's #142030 disc.
                    if (outerRy > 1.0f)
                    {
                        using (GraphicsPath lidPath = CreateEyePath(cx, cy, outerR, outerRy))
                        {
                            using (var bgBrush = new SolidBrush(BgColor))
                            {
                                g.FillPath(bgBrush, lidPath);
                            }

                            // Clip the iris inside the closing eyelid so it tucks behind the lids.
                            using (Region prevClip = g.Clip)
                            {
                                g.SetClip(lidPath, CombineMode.Intersect);

                                if (irisR * openness > 0.6f)
                                {
                                    float irisH = irisR * 2f * (0.25f + 0.75f * openness);
                                    float irisW = irisR * 2f * (1.0f - 0.12f * (1.0f - openness));
                                    using (var irisBrush = new SolidBrush(AccentColor))
                                    {
                                        g.FillEllipse(irisBrush, cx - irisW / 2f, cy - irisH / 2f, irisW, irisH);
                                    }
                                }

                                g.Clip = prevClip;
                            }
                        }

                        // Outer sky-blue ring (fades slightly wider at corners as the lid closes).
                        using (GraphicsPath ringPath = CreateEyePath(cx, cy, ringRx, ringRy))
                        {
                            float strokeWidth = Math.Max(3.5f, (outerR * 0.22f) * (0.45f + 0.55f * openness));
                            using (var ringPen = new Pen(AccentColor, strokeWidth))
                            {
                                ringPen.LineJoin = LineJoin.Round;
                                ringPen.StartCap = LineCap.Round;
                                ringPen.EndCap = LineCap.Round;
                                g.DrawPath(ringPen, ringPath);
                            }
                        }
                    }
                    else
                    {
                        // Fully closed: sleek horizontal glowing lid line.
                        float halfLen = outerR * 0.88f;
                        int alpha = (int)Math.Round(255f * lineFade);
                        using (var glowPen = new Pen(Color.FromArgb((int)(alpha * 0.35f), AccentColor), 12f))
                        using (var linePen = new Pen(Color.FromArgb(alpha, AccentColor), 4.5f))
                        {
                            glowPen.StartCap = LineCap.Round;
                            glowPen.EndCap = LineCap.Round;
                            linePen.StartCap = LineCap.Round;
                            linePen.EndCap = LineCap.Round;
                            g.DrawLine(glowPen, cx - halfLen, cy, cx + halfLen, cy);
                            g.DrawLine(linePen, cx - halfLen, cy, cx + halfLen, cy);
                        }
                    }
                }

                PushBitmap(bmp, (byte)Math.Max(0, Math.Min(255, (int)Math.Round(globalAlpha * 255f))));
            }
        }

        // Exact 4-segment cubic Bezier circle when rx == ry; naturally folds into an almond eyelid
        // as ry shrinks toward 0.
        private static GraphicsPath CreateEyePath(float cx, float cy, float rx, float ry)
        {
            var path = new GraphicsPath();
            float ratio = rx > 0.001f ? Math.Max(0f, Math.Min(1f, ry / rx)) : 0f;
            float kx = rx * CircleKappa;
            // Perfect circle when open (ratio = 1); corners pinch smoothly into an almond eyelid as it closes.
            float ky = ry * CircleKappa * ratio;

            // Left corner -> top peak -> right corner (upper eyelid)
            path.AddBezier(
                cx - rx, cy,
                cx - rx, cy - ky,
                cx - kx, cy - ry,
                cx, cy - ry);
            path.AddBezier(
                cx, cy - ry,
                cx + kx, cy - ry,
                cx + rx, cy - ky,
                cx + rx, cy);
            // Right corner -> bottom peak -> left corner (lower eyelid)
            path.AddBezier(
                cx + rx, cy,
                cx + rx, cy + ky,
                cx + kx, cy + ry,
                cx, cy + ry);
            path.AddBezier(
                cx, cy + ry,
                cx - kx, cy + ry,
                cx - rx, cy + ky,
                cx - rx, cy);
            path.CloseFigure();
            return path;
        }

        private void PushBitmap(Bitmap bmp, byte constantAlpha)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);

                var size = new SIZE { cx = CanvasSize, cy = CanvasSize };
                var src = new POINT { x = 0, y = 0 };
                var dst = new POINT { x = _bounds.X, y = _bounds.Y };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = constantAlpha,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(_window.Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static float EaseOutCubic(float x)
        {
            float inv = 1f - x;
            return 1f - inv * inv * inv;
        }

        private static float EaseInOutCubic(float x)
        {
            return x < 0.5f
                ? 4f * x * x * x
                : 1f - (float)Math.Pow(-2f * x + 2f, 3) / 2f;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispose();
            }
            if (_window != null && _window.Handle != IntPtr.Zero)
            {
                _window.DestroyHandle();
            }
        }
    }
}
