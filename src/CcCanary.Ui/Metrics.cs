namespace CcCanary.Ui;

/// <summary>
/// Sizes measured on the decided pictures (design/gui/v3 and v4, 1536x1024 with a 9px margin around the window).
/// All are in design units: one unit is one pixel of those pictures. CanaryShell scales the whole window by <see cref="Scale"/>.
/// </summary>
public static class Metrics
{
    public const double DesignWidth = 1518;
    public const double DesignHeight = 1002;
    /// <summary>Design units to WPF units (the window is about 949x626 at 100%).</summary>
    public const double Scale = 0.625;

    public const double TitleBar = 60;
    public const double NavWidth = 134;
    public const double NavItemWidth = 110;
    public const double NavItemHeight = 92;
    public const double NavGap = 4;
    public const double NavIcon = 46;
    public const double CaptionButton = 66;

    public const double FrameRadius = 14;
    public const double CardRadius = 16;
    public const double FieldRadius = 10;
    public const double Line = 1.5;

    public const double SideMargin = 29;
    public const double BottomMargin = 38;
    public const double Gap = 18;
    public const double ButtonGap = 24;
    public const double HeaderHeight = 230;
    public const double HeaderIndent = 14;
    /// <summary>The headline sits above the middle of the top row, level with the canary's face and chest.</summary>
    public const double HeaderLift = 22;
    public const double NavTop = 40;
    public const double FactText = 29;

    public const double CanaryCorner = 220;
    public const double CanaryCornerRight = 72;

    public const double SmallText = 20;
    public const double Text = 26;
    public const double TitleText = 29;
    public const double ButtonText = 30;
    public const double HeadlineText = 62;
    public const double BubbleText = 34;

    public const double ButtonHeight = 84;
    public const double FieldHeight = 54;
    public const double CheckSize = 30;
    public const double TableHeadHeight = 54;
    public const double TableRowHeight = 70;
    public const double StepCircle = 72;
    public const double StepWidth = 150;
}
