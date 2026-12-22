namespace QuoteWidget.Models;

/// <summary>遇见记录：挂件上展示过的一句话。</summary>
public class EncounterEntry
{
    public string Text { get; set; } = "";
    public string Source { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTime At { get; set; }
}
