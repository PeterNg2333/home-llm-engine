namespace HomeLlm.Core.Config;

public sealed record ModelSpec
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public FileSet Weights { get; init; } = new();
    public FileSet? Mmproj { get; init; }
    public Dictionary<string, ProfileSpec> Profiles { get; init; } = [];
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
