using System.Drawing.Drawing2D;
using HomeLlm.Core.Engine;

namespace HomeLlm.App;

static class StateIcon
{
    static readonly Dictionary<EngineState, Icon> Cache = [];

    public static Color ColorOf(EngineState state) => state switch
    {
        EngineState.Ready => Color.FromArgb(46, 160, 67),
        EngineState.Loading or EngineState.Restarting => Color.FromArgb(210, 153, 34),
        EngineState.Failed => Color.FromArgb(207, 34, 46),
        _ => Color.FromArgb(110, 118, 129),
    };

    public static Icon For(EngineState state)
    {
        if (Cache.TryGetValue(state, out var icon))
        {
            return icon;
        }
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(ColorOf(state));
            graphics.FillEllipse(fill, 3, 3, 26, 26);
            using var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
            TextRenderer.DrawText(graphics, "L", font, new Rectangle(3, 3, 26, 26), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        icon = Icon.FromHandle(bitmap.GetHicon());
        Cache[state] = icon;
        return icon;
    }
}
