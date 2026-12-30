namespace CcCanary.Ui;

/// <summary>The line icons of the pictures, drawn as shapes on a 24x24 grid (no icon font, no picture files).</summary>
public enum Glyph
{
    Home, Folder, Shield, ShieldCheck, Bars, Gear, Person, People, Lock, Key,
    Warning, Error, Octagon, Calendar, Signal, Document, Swap, Graph, Robot, Search,
    Clock, History, Plus, ArrowLeft, ArrowRight, External, Refresh, Tag, Clipboard, Box,
    Check, Close, Minimize, Maximize, Restore, Pause, ChevronRight, ChevronDown, Network,
}

internal static class GlyphPaths
{
    public const double Grid = 24;

    public static string Of(Glyph g) => g switch
    {
        Glyph.Home => "M3,11 L12,3.5 L21,11 M5.5,9.5 V20 H10 V14.5 H14 V20 H18.5 V9.5",
        Glyph.Folder => "M3,6.5 Q3,5 4.5,5 H9 L11.5,7.5 H19.5 Q21,7.5 21,9 V17.5 Q21,19 19.5,19 H4.5 Q3,19 3,17.5 Z",
        Glyph.Shield => "M12,2.5 L20,5.5 V11.5 C20,16.5 16.5,20 12,21.8 C7.5,20 4,16.5 4,11.5 V5.5 Z",
        Glyph.ShieldCheck => "M12,2.5 L20,5.5 V11.5 C20,16.5 16.5,20 12,21.8 C7.5,20 4,16.5 4,11.5 V5.5 Z M8,11.8 L11,14.8 L16.2,9",
        Glyph.Bars => "M5,20 V15 M10,20 V11 M15,20 V7.5 M20,20 V4",
        Glyph.Gear => "M10.3,2.8 H13.7 L14.3,5.3 L16,6.2 L18.4,5.3 L20.6,8.6 L18.8,10.5 V13.5 L20.6,15.4 L18.4,18.7 L16,17.8 L14.3,18.7 L13.7,21.2 H10.3 L9.7,18.7 L8,17.8 L5.6,18.7 L3.4,15.4 L5.2,13.5 V10.5 L3.4,8.6 L5.6,5.3 L8,6.2 L9.7,5.3 Z M15.2,12 A3.2,3.2 0 1 1 8.8,12 A3.2,3.2 0 1 1 15.2,12 Z",
        Glyph.Person => "M16,7.5 A4,4 0 1 1 8,7.5 A4,4 0 1 1 16,7.5 Z M4,21 C4,16 7.5,14 12,14 C16.5,14 20,16 20,21",
        Glyph.People => "M12.5,8 A3.5,3.5 0 1 1 5.5,8 A3.5,3.5 0 1 1 12.5,8 Z M2.5,20 C2.5,15.5 5.5,14 9,14 C12.5,14 15.5,15.5 15.5,20 M15,4.8 A3.2,3.2 0 0 1 15,11.2 M17,14.3 C19.8,15 21.5,16.8 21.5,20",
        Glyph.Lock => "M5,11 H19 V21 H5 Z M8,11 V7.5 A4,4 0 0 1 16,7.5 V11 M12,15 V17.5",
        Glyph.Key => "M12,9 A4.5,4.5 0 1 1 3,9 A4.5,4.5 0 1 1 12,9 Z M10.8,12 L20,21 M16,17 L18.5,14.5",
        Glyph.Warning => "M12,3 L22,20.5 H2 Z M12,9.5 V14.5 M12,17.3 V17.6",
        Glyph.Error => "M21.5,12 A9.5,9.5 0 1 1 2.5,12 A9.5,9.5 0 1 1 21.5,12 Z M8.5,8.5 L15.5,15.5 M15.5,8.5 L8.5,15.5",
        Glyph.Octagon => "M8,2.5 H16 L21.5,8 V16 L16,21.5 H8 L2.5,16 V8 Z M12,7 V13.5 M12,16.6 V17",
        Glyph.Calendar => "M4,5.5 H20 V20.5 H4 Z M4,10 H20 M8.5,3 V7.5 M15.5,3 V7.5",
        Glyph.Signal => "M13.4,12 A1.4,1.4 0 1 1 10.6,12 A1.4,1.4 0 1 1 13.4,12 Z M8,8.5 Q6,12 8,15.5 M16,8.5 Q18,12 16,15.5 M5,6 Q1.5,12 5,18 M19,6 Q22.5,12 19,18",
        Glyph.Document => "M6,3 H14 L19,8 V21 H6 Z M9,11 H16 M9,14.5 H16 M9,18 H13",
        Glyph.Swap => "M4,8 H20 M16,4 L20,8 L16,12 M20,16.5 H4 M8,12.5 L4,16.5 L8,20.5",
        Glyph.Graph => "M3,3 V21 H21 M6,16 L11,10.5 L14,13.5 L20,6.5 M15.5,6.5 H20 V11",
        Glyph.Robot => "M5,9 H19 V20 H5 Z M12,9 V5 M13.3,4 A1.3,1.3 0 1 1 10.7,4 A1.3,1.3 0 1 1 13.3,4 Z M9,13 V14 M15,13 V14 M9.5,17 H14.5 M2.5,12.5 V16.5 M21.5,12.5 V16.5",
        Glyph.Search => "M17,10 A7,7 0 1 1 3,10 A7,7 0 1 1 17,10 Z M15,15 L21,21",
        Glyph.Clock => "M21.5,12 A9.5,9.5 0 1 1 2.5,12 A9.5,9.5 0 1 1 21.5,12 Z M12,6.5 V12 H16.5",
        Glyph.History => "M4,8 A9,9 0 1 1 3,12.5 M3,4 V8.5 H7.5 M12,7 V12.5 L15.5,14.5",
        Glyph.Plus => "M12,4 V20 M4,12 H20",
        Glyph.ArrowLeft => "M20,12 H4 M10,6 L4,12 L10,18",
        Glyph.ArrowRight => "M4,12 H20 M14,6 L20,12 L14,18",
        Glyph.External => "M10,5 H4 V20 H19 V14 M14,4 H20 V10 M20,4 L11,13",
        Glyph.Refresh => "M19.5,9 A8,8 0 0 0 5,8 M5,3.5 V8.5 H10 M4.5,15 A8,8 0 0 0 19,16 M19,20.5 V15.5 H14",
        Glyph.Tag => "M3,12 L12,3 H21 V12 L12,21 Z M17,6.6 V7.2",
        Glyph.Clipboard => "M8,5 H5 V21 H19 V5 H16 M8.5,3 H15.5 V7 H8.5 Z M9,12 H15 M9,16 H15",
        Glyph.Box => "M12,2.5 L21,7 V17 L12,21.5 L3,17 V7 Z M3,7 L12,11.5 L21,7 M12,11.5 V21.5",
        Glyph.Check => "M4,13 L9.5,18.5 L20,7",
        Glyph.Close => "M5,5 L19,19 M19,5 L5,19",
        Glyph.Minimize => "M4,12 H20",
        Glyph.Maximize => "M5,5 H19 V19 H5 Z",
        Glyph.Restore => "M4,8 H16 V20 H4 Z M8,8 V4 H20 V16 H16",
        Glyph.Pause => "M21.5,12 A9.5,9.5 0 1 1 2.5,12 A9.5,9.5 0 1 1 21.5,12 Z M9.5,8.5 V15.5 M14.5,8.5 V15.5",
        Glyph.ChevronRight => "M9,5 L16,12 L9,19",
        Glyph.ChevronDown => "M5,9 L12,16 L19,9",
        Glyph.Network => "M9,3 H15 V8 H9 Z M3,16 H9 V21 H3 Z M15,16 H21 V21 H15 Z M12,8 V12 M6,16 V12 H18 V16",
        _ => throw new ArgumentOutOfRangeException(nameof(g)),
    };
}
