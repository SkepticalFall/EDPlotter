using System.Collections.ObjectModel;

namespace EDPlotter.Models;

public sealed class SavedSurvey
{
    public string Name { get; set; } = "Boxel Survey";

    public string Prefix { get; set; } = string.Empty;

    public int StartIndex { get; set; }

    public int Count { get; set; }

    public bool SkipVisitedSystems { get; set; }

    public bool SkipEdsmSystems { get; set; } = true;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public ObservableCollection<TargetItem> Targets { get; set; } = [];
}
