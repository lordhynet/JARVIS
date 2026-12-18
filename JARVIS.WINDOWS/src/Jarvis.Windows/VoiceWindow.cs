using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Jarvis.Windows.Client;

namespace Jarvis.Windows;

/// <summary>
/// The visible face of the companion. It opens filling the screen: one big glowing circle that is red whenever the microphone is on.
/// The circle breathes while it waits for the wake phrase and swells with the owner's voice and with JARVIS's during a conversation.
/// It only shows state and passes presses on; the tray companion and its controller own every decision. Closing it hides it, and
/// the companion keeps running by the clock.
/// </summary>
internal sealed class VoiceWindow : Form
{
    private readonly Stage stage = new() { Dock = DockStyle.Fill };
    private readonly Button talk = Flat("Talk now (Ctrl+Alt+J)");
    private readonly Button setup = Flat("Connection…");
    private VoiceFace face = VoiceFace.For(CompanionState.Off, false, null);
    public event Action<VoicePress>? Pressed;
    public event Action? Talk, Setup, Hidden;
    public bool Leaving;
    /// <summary>Where the circle reads loudness from (0 to 1 each), or null when nothing is connected.</summary>
    public void Follow(Func<(float Heard, float Spoke)>? levels) => stage.Levels = levels;

    public VoiceWindow()
    {
        Text = "JARVIS"; ShowIcon = false; MinimumSize = new Size(460, 560); Size = new Size(900, 700);
        StartPosition = FormStartPosition.CenterScreen; WindowState = FormWindowState.Maximized; BackColor = Stage.Night;
        stage.Controls.Add(talk); stage.Controls.Add(setup); Controls.Add(stage);
        stage.Pressed += () => { if (face.Press != VoicePress.None) Pressed?.Invoke(face.Press); };
        talk.Click += (_, _) => Talk?.Invoke(); setup.Click += (_, _) => Setup?.Invoke();
        stage.Resize += (_, _) => Place(); Place();
        Render(face);
    }

    private static Button Flat(string text)
    {
        var button = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(36, 44, 84),
            Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11f), Padding = new Padding(12, 6, 12, 6), Cursor = Cursors.Hand, UseMnemonic = false };
        button.FlatAppearance.BorderColor = Color.FromArgb(96, 110, 180); button.FlatAppearance.MouseOverBackColor = Color.FromArgb(54, 66, 120);
        return button;
    }

    private void Place()
    {
        var gap = 16; var width = talk.Width + gap + setup.Width; var top = stage.ClientSize.Height - talk.Height - 28;
        talk.Location = new Point((stage.ClientSize.Width - width) / 2, top); setup.Location = new Point(talk.Right + gap, top);
        stage.Floor = top - 12;
    }

    public void Render(VoiceFace next)
    {
        face = next; stage.Show(next);
        talk.Enabled = next.Press is VoicePress.Start or VoicePress.Stop;
        Text = next.MicrophoneOn ? "JARVIS — microphone on" : "JARVIS";
    }

    public void Reveal()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Maximized;
        TopMost = true; TopMost = false; Activate(); stage.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!Leaving && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); Hidden?.Invoke(); }
        base.OnFormClosing(e);
    }

    /// <summary>Paints the whole face itself, so the colours and the moving rings sit on one background. The circle is the button.</summary>
    private sealed class Stage : Control
    {
        public static readonly Color Night = Color.FromArgb(10, 14, 40);
        private readonly System.Windows.Forms.Timer clock = new() { Interval = 40 };
        private VoiceFace face = VoiceFace.For(CompanionState.Off, false, null);
        private RectangleF circle; private float phase, breath, level; private bool hot, down;
        // One activation per physical key press: held keys repeat KeyDown, which must not undo a Stop (E402-2).
        private readonly KeyPressLatch keys = new();
        public int Floor;
        public Func<(float Heard, float Spoke)>? Levels;
        public event Action? Pressed;

        public Stage()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true; AccessibleRole = AccessibleRole.PushButton;
            clock.Tick += (_, _) =>
            {
                var loud = 0f;
                if (face.Tone == VoiceTone.Live && Levels is { } read) { var (heard, spoke) = read(); loud = Math.Clamp(Math.Max(heard, spoke), 0f, 1f); }
                // Rise fast and fall slowly, the way a voice meter does, so the circle follows speech without flickering.
                level += (loud - level) * (loud > level ? 0.55f : 0.14f);
                phase = (phase + (face.Tone == VoiceTone.Live ? 0.018f + 0.030f * level : 0.016f)) % 1f;
                breath = (breath + 0.085f) % (2 * MathF.PI);
                Invalidate();
            };
        }

        public void Show(VoiceFace next)
        {
            face = next; AccessibleName = next.Title + ". " + next.Button; AccessibleDescription = next.Hint;
            // The rings move only while the microphone is on, so movement itself means "listening".
            var moving = next.MicrophoneOn;
            if (moving && !clock.Enabled) clock.Start(); else if (!moving && clock.Enabled) { clock.Stop(); phase = breath = level = 0; }
            Invalidate();
        }

        private bool Over(Point p)
        {
            var dx = p.X - (circle.X + circle.Width / 2); var dy = p.Y - (circle.Y + circle.Height / 2); var r = circle.Width / 2;
            return dx * dx + dy * dy <= r * r;
        }
        protected override void OnMouseMove(MouseEventArgs e) { var over = Over(e.Location) && face.Press != VoicePress.None; if (over != hot) { hot = over; Cursor = over ? Cursors.Hand : Cursors.Default; Invalidate(); } base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left && Over(e.Location)) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { var press = down && Over(e.Location); down = false; Invalidate(); if (press) Pressed?.Invoke(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { keys.Reset(); Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys key) => key is Keys.Space or Keys.Enter || base.IsInputKey(key);
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Space or Keys.Enter) { e.Handled = true; if (keys.Down((int)e.KeyCode)) Pressed?.Invoke(); } base.OnKeyDown(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode is Keys.Space or Keys.Enter) keys.Up((int)e.KeyCode); base.OnKeyUp(e); }
        protected override void Dispose(bool disposing) { if (disposing) clock.Dispose(); base.Dispose(disposing); }

        private static (Color Top, Color Bottom, Color Glow) Colours(VoiceTone tone) => tone switch
        {
            VoiceTone.Live => (Color.FromArgb(255, 70, 60), Color.FromArgb(255, 128, 24), Color.FromArgb(255, 90, 60)),
            VoiceTone.Waiting => (Color.FromArgb(255, 64, 86), Color.FromArgb(176, 16, 48), Color.FromArgb(255, 48, 80)),
            VoiceTone.Busy => (Color.FromArgb(255, 208, 64), Color.FromArgb(255, 136, 0), Color.FromArgb(255, 176, 32)),
            VoiceTone.Problem => (Color.FromArgb(156, 132, 255), Color.FromArgb(84, 64, 190), Color.FromArgb(140, 120, 255)),
            _ => (Color.FromArgb(40, 208, 226), Color.FromArgb(48, 104, 255), Color.FromArgb(48, 150, 255)),
        };

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var area = ClientRectangle; if (area.Width < 10 || area.Height < 10) return;
            var (top, bottom, glow) = Colours(face.Tone);
            // Background: night blue, warming toward the button's colour at the bottom.
            var tint = Color.FromArgb((Night.R * 3 + glow.R) / 5, (Night.G * 4 + glow.G) / 7, (Night.B * 3 + glow.B) / 5);
            using (var sky = new LinearGradientBrush(area, Night, tint, LinearGradientMode.Vertical)) g.FillRectangle(sky, area);

            var floor = Floor > 0 ? Floor : area.Height; var size = Math.Max(140f, Math.Min(area.Width * 0.46f, floor * 0.54f));
            var titleSize = Math.Clamp(floor / 24f, 15f, 40f); var hintSize = Math.Clamp(floor / 48f, 10f, 20f);
            var centre = new PointF(area.Width / 2f, floor * 0.38f);
            var rest = new RectangleF(centre.X - size / 2, centre.Y - size / 2, size, size);
            // The circle swells with the voice in a conversation and breathes slowly while it waits for the wake phrase.
            var pulse = face.Tone == VoiceTone.Live ? 0.04f + 0.96f * level : face.Tone == VoiceTone.Waiting ? 0.16f * (0.5f + 0.5f * MathF.Sin(breath)) : 0f;
            var swell = size * 0.17f * pulse; circle = RectangleF.Inflate(rest, swell / 2, swell / 2);

            var reach = size * (0.34f + 0.42f * pulse); var aura = RectangleF.Inflate(circle, reach, reach);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(aura);
                using var light = new PathGradientBrush(path) { CenterColor = Color.FromArgb((int)(face.MicrophoneOn ? 120 + 120 * pulse : 84), glow), SurroundColors = [Color.FromArgb(0, glow)],
                    FocusScales = new PointF(0.42f, 0.42f) };
                g.FillEllipse(light, aura);
            }

            if (face.MicrophoneOn)
                for (var i = 0; i < 3; i++)
                {
                    var t = (phase + i / 3f) % 1f; var grow = size * (0.06f + (0.55f + 0.35f * pulse) * t); var ring = RectangleF.Inflate(circle, grow / 2, grow / 2);
                    using var pen = new Pen(Color.FromArgb((int)(150 * (1 - t)), glow), Math.Max(2f, size / 60f)); g.DrawEllipse(pen, ring);
                }
            else { using var halo = new Pen(Color.FromArgb(70, glow), Math.Max(2f, size / 50f)); g.DrawEllipse(halo, RectangleF.Inflate(circle, size * 0.05f, size * 0.05f)); }

            var a = top; var b = bottom;
            if (face.Press == VoicePress.None) { a = ControlPaint.Dark(a, 0.05f); b = ControlPaint.Dark(b, 0.05f); }
            else if (down) { a = ControlPaint.Dark(a, 0.04f); b = ControlPaint.Dark(b, 0.04f); }
            else if (hot) { a = ControlPaint.Light(a, 0.3f); b = ControlPaint.Light(b, 0.3f); }
            using (var fill = new LinearGradientBrush(RectangleF.Inflate(circle, 2, 2), a, b, LinearGradientMode.ForwardDiagonal)) g.FillEllipse(fill, circle);
            if (face.Tone == VoiceTone.Live) { using var white = new Pen(Color.White, Math.Max(4f, size / 34f)); g.DrawEllipse(white, RectangleF.Inflate(circle, -size * 0.05f, -size * 0.05f)); }
            if (Focused) { using var focus = new Pen(Color.White, 2f) { DashStyle = DashStyle.Dash }; g.DrawEllipse(focus, RectangleF.Inflate(circle, size * 0.09f, size * 0.09f)); }

            using var centred = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var above = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };
            var family = SystemFonts.MessageBoxFont!.FontFamily;
            using (var caption = new Font(family, Math.Clamp(size / 11f, 12f, 34f), FontStyle.Bold)) g.DrawString(face.Button, caption, Brushes.White, RectangleF.Inflate(circle, -size * 0.12f, -size * 0.12f), centred);
            var y = rest.Bottom + size * 0.17f;
            using (var title = new Font(family, titleSize, FontStyle.Bold))
            {
                var box = new RectangleF(area.Width * 0.06f, y, area.Width * 0.88f, title.GetHeight(g) * 2.2f);
                g.DrawString(face.Title, title, Brushes.White, box, above); y += g.MeasureString(face.Title, title, (int)box.Width, above).Height + titleSize * 0.4f;
            }
            using (var hint = new Font(family, hintSize))
            using (var soft = new SolidBrush(Color.FromArgb(206, 214, 246)))
                g.DrawString(face.Hint, hint, soft, new RectangleF(area.Width * 0.14f, y, area.Width * 0.72f, Math.Max(0, floor - y)), above);
        }
    }
}
