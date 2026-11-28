using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Archify.RoslynHelper;

// Input protocol: captured source bytes and project structure, decoded by the
// Node adapter. All paths are repository-relative POSIX paths. The helper never
// receives or opens the analyzed repository root.
public sealed class HelperInput
{
    public HelperInput()
    {
        Sources = new Dictionary<string, string>();
        Projects = new List<ProjectInput>();
        LooseFiles = new List<string>();
    }

    [JsonPropertyName("sources")] public Dictionary<string, string> Sources { get; set; }
    [JsonPropertyName("projects")] public List<ProjectInput> Projects { get; set; }
    [JsonPropertyName("looseFiles")] public List<string> LooseFiles { get; set; }
}

public sealed class ProjectInput
{
    public ProjectInput()
    {
        Id = "";
        Name = "";
        Files = new List<string>();
        References = new List<string>();
    }

    [JsonPropertyName("id")] public string Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; }
    [JsonPropertyName("files")] public List<string> Files { get; set; }
    [JsonPropertyName("references")] public List<string> References { get; set; }
}

public sealed class HelperOutput
{
    public HelperOutput()
    {
        Version = 1;
        Tool = new ToolInfo();
        Files = new List<FileOutput>();
    }

    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("tool")] public ToolInfo Tool { get; set; }
    [JsonPropertyName("files")] public List<FileOutput> Files { get; set; }
}

public sealed class ToolInfo
{
    public ToolInfo()
    {
        Roslyn = "";
        Runtime = "";
    }

    [JsonPropertyName("roslyn")] public string Roslyn { get; set; }
    [JsonPropertyName("runtime")] public string Runtime { get; set; }
}

public sealed class FileOutput
{
    public FileOutput()
    {
        Path = "";
        References = new List<ReferenceOutput>();
        Functions = new List<FunctionOutput>();
    }

    [JsonPropertyName("path")] public string Path { get; set; }
    [JsonPropertyName("syntaxError")] public string? SyntaxError { get; set; }
    [JsonPropertyName("references")] public List<ReferenceOutput> References { get; set; }
    [JsonPropertyName("functions")] public List<FunctionOutput> Functions { get; set; }
}

// status: "source" — bound to a type declared in another captured file;
// "ambiguous" — binding candidates span more than one captured source type;
// "unbound-internal" — nothing bound, but the written namespace matches a
// captured namespace; "unbound-external" — nothing bound and no captured
// namespace matches (missing third-party or out-of-scope type).
public sealed class ReferenceOutput
{
    public ReferenceOutput()
    {
        Specifier = "";
        Status = "";
    }

    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("specifier")] public string Specifier { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; }
    [JsonPropertyName("target")] public string? Target { get; set; }
}

public sealed class FunctionOutput
{
    public FunctionOutput()
    {
        Name = "";
        Qualname = "";
        SyntaxKind = "";
    }

    [JsonPropertyName("name")] public string Name { get; set; }
    [JsonPropertyName("qualname")] public string Qualname { get; set; }
    [JsonPropertyName("syntaxKind")] public string SyntaxKind { get; set; }
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("endLine")] public int EndLine { get; set; }
    [JsonPropertyName("endColumn")] public int EndColumn { get; set; }
    [JsonPropertyName("complexity")] public int Complexity { get; set; }
    [JsonPropertyName("nesting")] public int Nesting { get; set; }
    [JsonPropertyName("deepestLine")] public int DeepestLine { get; set; }
}
