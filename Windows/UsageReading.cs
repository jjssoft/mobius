namespace Mobius;

internal sealed record UsageReading(DateTimeOffset ObservedAt, IReadOnlyList<UsageWindow> Windows);
internal sealed record UsageWindow(double UsedPercent, DateTimeOffset? ResetsAt, string Label = "Rolling");
