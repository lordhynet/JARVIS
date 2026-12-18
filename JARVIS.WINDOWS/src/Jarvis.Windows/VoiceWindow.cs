using System.Drawing.Drawing2D;
using Jarvis.Windows.Client;

namespace Jarvis.Windows;

/// <summary>
/// The visible face of the companion: one big button that is red whenever the microphone is on, and words saying what is happening.
/// It only shows state and passes presses on; the tray companion and its controller own every decision. Closing it hides it, and the
/// companion keeps running by the clock.
/// </summary>
internal sealed class VoiceWindow : Form
{
    private readonly BigButton button = new() { Size = new Size(220, 220), Anchor = AnchorStyles.None };
    private readonly Label title = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, UseMnemonic = false, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 15f, FontStyle.Bold) };
    private readonly Label hint = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopCenter, UseMnemonic = false };
    private readonly Button talk = new() { Text = "Talk now (Ctrl+Alt+J)", AutoSize = true };
    private readonly Button setup = new() { Text = "Connection…", AutoSize = true };
    private VoiceFace face = VoiceFace.For(CompanionState.Off, false, null);
    public event Action<VoicePress>? Pressed;
    public event Action? Talk, Setup, Hidden;
    public bool Leaving;

    public VoiceWindow()
    {
        Text = "JARVIS"; StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(380, 480);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; ShowIcon = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 240)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var row = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.None, WrapContents = false };
        row.Controls.Add(talk); row.Controls.Add(setup);
        layout.Controls.Add(button, 0, 0); layout.Controls.Add(title, 0, 1); layout.Controls.Add(hint, 0, 2); layout.Controls.Add(row, 0, 3);
        Controls.Add(layout);
        button.Click += (_, _) => { if (face.Press != VoicePress.None) Pressed?.Invoke(face.Press); };
        talk.Click += (_, _) => Talk?.Invoke(); setup.Click += (_, _) => Setup?.Invoke();
        Render(face);
    }

    public void Render(VoiceFace next)
    {
        face = next; title.Text = next.Title; hint.Text = next.Hint;
        button.Caption = next.Button; button.Tone = next.Tone; button.Enabled = next.Press != VoicePress.None;
        button.AccessibleName = next.Title + ". " + next.Button; button.AccessibleDescription = next.Hint;
        talk.Enabled = next.Press is VoicePress.Start or VoicePress.Stop;
        Text = next.MicrophoneOn ? "JARVIS — microphone on" : "JARVIS";
        button.Invalidate();
    }

    public void Reveal()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        TopMost = true; TopMost = false; Activate(); button.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!Leaving && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); Hidden?.Invoke(); }
        base.OnFormClosing(e);
    }

    private sealed class BigButton : Control
    {
        public string Caption = ""; public VoiceTone Tone;
        private bool hot, down;
        public BigButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
            TabStop = true; AccessibleRole = AccessibleRole.PushButton; Cursor = Cursors.Hand;
            Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 14f, FontStyle.Bold);
        }
        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { Focus(); down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys key) => key is Keys.Space or Keys.Enter || base.IsInputKey(key);
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Space or Keys.Enter) { e.Handled = true; OnClick(EventArgs.Empty); } base.OnKeyDown(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.Clear(Parent?.BackColor ?? SystemColors.Control);
            var fill = Tone switch
            {
                VoiceTone.Live => Color.FromArgb(220, 30, 30), VoiceTone.Waiting => Color.FromArgb(176, 24, 24),
                VoiceTone.Busy => Color.FromArgb(196, 122, 0), VoiceTone.Problem => Color.FromArgb(96, 96, 104), _ => Color.FromArgb(58, 64, 74),
            };
            if (!Enabled) fill = ControlPaint.Dark(fill, 0.1f); else if (down) fill = ControlPaint.Dark(fill, 0.08f); else if (hot) fill = ControlPaint.Light(fill, 0.25f);
            var circle = new Rectangle(8, 8, Width - 16, Height - 16);
            using (var brush = new SolidBrush(fill)) g.FillEllipse(brush, circle);
            if (Tone == VoiceTone.Live) { using var ring = new Pen(Color.White, 5f); g.DrawEllipse(ring, Rectangle.Inflate(circle, -9, -9)); }
            if (Focused) { using var focus = new Pen(SystemColors.Highlight, 3f); g.DrawEllipse(focus, Rectangle.Inflate(circle, 5, 5)); }
            TextRenderer.DrawText(g, Caption, Font, circle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }
    }
}
