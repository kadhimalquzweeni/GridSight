using System.Text.Json;

namespace GridSight.Core;

public sealed record GridSightPersistedJob(
    Guid Id,
    DateTimeOffset SubmittedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string State,
    int ProgressPercent,
    string Stage,
    string? Error,
    string OptionsJson)
{
    public GridSightJobOptions DeserializeOptions()
        => JsonSerializer.Deserialize<GridSightJobOptions>(OptionsJson)
            ?? throw new InvalidDataException($"Job '{Id}' has invalid persisted options.");
}
