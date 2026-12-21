using Cleanuparr.Persistence.Models.Configuration.QueueCleaner;

namespace Cleanuparr.Api.Features.QueueCleaner.Contracts.Responses;

public sealed record AiImportConfigResponse
{
    public bool Enabled { get; init; }

    public int ConfidenceThreshold { get; init; }

    public int TimeoutSeconds { get; init; }

    public int TickBudgetSeconds { get; init; }

    public int BreakerFailureThreshold { get; init; }

    public int BreakerCooldownMinutes { get; init; }

    public int SkipBudget { get; init; }

    public int DecisionCacheTtlHours { get; init; }

    public required string OllamaUrl { get; init; }

    public required string Model { get; init; }

    public required string TargetMessagePrefix { get; init; }

    public static AiImportConfigResponse From(AiImportConfig config) => new()
    {
        Enabled = config.Enabled,
        ConfidenceThreshold = config.ConfidenceThreshold,
        TimeoutSeconds = config.TimeoutSeconds,
        TickBudgetSeconds = config.TickBudgetSeconds,
        BreakerFailureThreshold = config.BreakerFailureThreshold,
        BreakerCooldownMinutes = config.BreakerCooldownMinutes,
        SkipBudget = config.SkipBudget,
        DecisionCacheTtlHours = config.DecisionCacheTtlHours,
        OllamaUrl = config.OllamaUrl,
        Model = config.Model,
        TargetMessagePrefix = config.TargetMessagePrefix,
    };
}
