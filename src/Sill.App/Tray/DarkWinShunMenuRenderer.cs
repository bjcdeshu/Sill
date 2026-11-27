#nullable enable
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Sill.App.Tray;

internal sealed class DarkWinShunColorTable : ProfessionalColorTable
{
    private static readonly Color SurfaceBg = Color.FromArgb(0x20, 0x20, 0x20);
    private static readonly Color HoverBg = Color.FromArgb(0x2E, 0x2E, 0x33);
    private static readonly Color BorderHairline = Color.FromArgb(34, 255, 255, 255);
    private static readonly Color DividerLine = Color.FromArgb(24, 255, 255, 255);

    public DarkWinShunColorTable()
    {
        UseSystemColors = false;
    }

    public override Color ToolStripDropDownBackground => SurfaceBg;
    public override Color MenuBorder => BorderHairline;
    public override Color MenuItemBorder => Color.Transparent;
    public override Color MenuItemSelected => HoverBg;
    public override Color MenuItemSelectedGradientBegin => HoverBg;
    public override Color MenuItemSelectedGradientEnd => HoverBg;
    public override Color MenuItemPressedGradientBegin => HoverBg;
    public override Color MenuItemPressedGradientEnd => HoverBg;
    public override Color ImageMarginGradientBegin => SurfaceBg;
    public override Color ImageMarginGradientMiddle => SurfaceBg;
    public override Color ImageMarginGradientEnd => SurfaceBg;
    public override Color SeparatorDark => DividerLine;
    public override Color SeparatorLight => Color.Transparent;
    public override Color CheckBackground => Color.FromArgb(0x32, 0x34, 0x3C);
    public override Color CheckSelectedBackground => Color.FromArgb(0x3A, 0x3D, 0x46);
    public override Color CheckPressedBackground => Color.FromArgb(0x3A, 0x3D, 0x46);
}

internal sealed class DarkWinShunMenuRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color SurfaceBg = Color.FromArgb(0x20, 0x20, 0x20);
    private static readonly Color HoverPillFill = Color.FromArgb(0x2C, 0x2C, 0x30);
    private static readonly Color HoverPillBorder = Color.FromArgb(32, 255, 255, 255);
    private static readonly Color OuterBorderColor = Color.FromArgb(36, 255, 255, 255);
    private static readonly Color DividerColor = Color.FromArgb(24, 255, 255, 255);
    private static readonly Color TextPrimary = Color.FromArgb(0xF2, 0xF2, 0xF5);
    private static readonly Color TextDisabled = Color.FromArgb(0x88, 0x88, 0x92);
    private static readonly Color AccentCheck = Color.FromArgb(0x7D, 0xD3, 0xFC);

    public DarkWinShunMenuRenderer() : base(new DarkWinShunColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(SurfaceBg);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        Rectangle rect = new(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var pen = new Pen(OuterBorderColor, 1f);
        e.Graphics.DrawRectangle(pen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled)
        {
            return;
        }

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle bounds = new(4, 1, e.Item.Width - 8, e.Item.Height - 2);
        using GraphicsPath path = CreateRoundedRect(bounds, 6f);
        using var fill = new SolidBrush(HoverPillFill);
        using var border = new Pen(HoverPillBorder, 1f);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(border, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? TextPrimary : TextDisabled;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Enabled == true ? Color.FromArgb(0xB8, 0xB8, 0xC2) : TextDisabled;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle r = e.ImageRectangle;
        using var pen = new Pen(AccentCheck, 1.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        float cx = r.Left + r.Width * 0.5f;
        float cy = r.Top + r.Height * 0.52f;
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(cx - 4.5f, cy - 0.2f),
            new PointF(cx - 1.2f, cy + 3.2f),
            new PointF(cx + 4.8f, cy - 3.6f)
        });
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(DividerColor, 1f);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2f;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
