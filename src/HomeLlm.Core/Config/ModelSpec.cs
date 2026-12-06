using System.Globalization;

namespace HomeLlm.Core.Config;

public sealed record ModelSpec
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? OwnedBy { get; init; }
    public string? CanonicalSlug { get; init; }
    public string? Tokenizer { get; init; }
    public long Created { get; init; }
    public Dictionary<string, string> ReasoningEfforts { get; init; } = [];
    public ModelPricing Pricing { get; init; } = new();
    public FileSet Weights { get; init; } = new();
    public FileSet? Mmproj { get; init; }
    public Dictionary<string, ProfileSpec> Profiles { get; init; } = [];
}

public sealed record ModelPricing
{
    public decimal PromptUsdPerMillion { get; init; }
    public decimal CompletionUsdPerMillion { get; init; }
    public decimal? CachedPromptUsdPerMillion { get; init; }

    public decimal EffectiveCachedPromptUsdPerMillion => CachedPromptUsdPerMillion ?? PromptUsdPerMillion;

    public decimal PromptPerToken => PromptUsdPerMillion / 1_000_000m;
    public decimal CompletionPerToken => CompletionUsdPerMillion / 1_000_000m;
    public decimal CachedPromptPerToken => EffectiveCachedPromptUsdPerMillion / 1_000_000m;

    public static string FormatPerToken(decimal usdPerToken) =>
        usdPerToken.ToString("0.############################", CultureInfo.InvariantCulture);
}

public sealed record FileSet
{
    public string Repo { get; init; } = "";
    public string Revision { get; init; } = "";
    public List<ModelFile> Files { get; init; } = [];
}

public sealed record ModelFile
{
    public string Path { get; init; } = "";
    public string Sha256 { get; init; } = "";
}

public sealed record ProfileSpec
{
    public string Description { get; init; } = "";
    public int Context { get; init; } = 8192;
    public bool Vision { get; init; }
    public double MinFreeRamGib { get; init; }
    public bool KvCache { get; init; } = true;
    public List<string> Args { get; init; } = [];
}

public sealed record ProfileRef(ModelSpec Model, string Name, ProfileSpec Spec)
{
    public string Reference => $"{Model.Id}/{Name}";
}

public sealed record LocalFile(FileSet Set, ModelFile File, string Path);
