using System.IO;

namespace EDPlotter.Models;

public sealed class AppSettings
{
    public string JournalFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Saved Games",
        "Frontier Developments",
        "Elite Dangerous");

    public string ScreenshotInputFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "Frontier Developments",
        "Elite Dangerous");

    public string ScreenshotOutputFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "Frontier Developments",
        "PNGs");

    public string ScreenshotNameFormat { get; set; } = "%s %Y-%m-%d %H-%M-%S";

    public bool ConvertScreenshots { get; set; } = true;

    public bool AutoCopyNextSystem { get; set; } = true;

    public bool AutoHonkEnabled { get; set; } = true;

    public bool AutoMapEnabled { get; set; } = true;

    public string AutoHonkKey { get; set; } = "C";

    public string AutoMapKey { get; set; } = "M";

    public double? WindowLeft { get; set; }

    public double? WindowTop { get; set; }

    public double? WindowWidth { get; set; }

    public double? WindowHeight { get; set; }

    public bool WindowWasMaximized { get; set; }

    public string LastCurrentSystem { get; set; } = string.Empty;

    public string LastCommander { get; set; } = string.Empty;

    public string LastBoxelPrefix { get; set; } = string.Empty;

    public int LastBoxelStart { get; set; }

    public int LastBoxelCount { get; set; } = 256;

    public bool LastBoxelSkipVisited { get; set; } = true;

    public bool LastBoxelSkipEdsm { get; set; } = true;

    public double LastJumpRange { get; set; } = 70;

    public double LastEfficiency { get; set; } = 60;

    public long TradePlotterProfitTally { get; set; }

    public DateTime? ExobiologyEarningsResetUtc { get; set; }
}
