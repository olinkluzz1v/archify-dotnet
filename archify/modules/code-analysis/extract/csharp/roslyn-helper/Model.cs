using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Archify.RoslynHelper;

// Input protocol: captured source bytes and project structure, decoded by the
// Node adapter. All paths are repository-relative POSIX paths. The helper never
// receives or opens the analyzed repository root.
public sealed class HelperInput
{
    [JsonPropertyName("sources")] public Dictionary<string, string> Sources { get; set; } = new();
    [JsonPropertyName("projects")] public List<ProjectInput> Projects { get; set; } = new();
    [JsonPropertyName("looseFiles")] public List<string> LooseFiles { get; set; } = new();
}

public sealed class ProjectInput
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("files")] public List<string> Files { get; set; } = new();
    [JsonPropertyName("references")] public List<string> References { get; set; } = new();
}

public sealed class HelperOutput
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("tool")] public ToolInfo Tool { get; set; } = new();
    [JsonPropertyName("files")] public List<FileOutput> Files { get; set; } = new();
}

public sealed class ToolInfo
{
    [JsonPropertyName("roslyn")] public string Roslyn { get; set; } = "";
    [JsonPropertyName("runtime")] public string Runtime { get; set; } = "";
}

public sealed class FileOutput
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("syntaxError")] public string? SyntaxError { get; set; }
    [JsonPropertyName("references")] public List<ReferenceOutput> References { get; set; } = new();
    [JsonPropertyName("functions")] public List<FunctionOutput> Functions { get; set; } = new();
}

// status: "source" — bound to a type declared in another captured file;
// "ambiguous" — binding candidates span more than one captured source type;
// "unbound-internal" — nothing bound, but the written namespace matches a
// captured namespace; "unbound-external" — nothing bound and no captured
// namespace matches (missing third-party or out-of-scope type).
public sealed class ReferenceOutput
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("specifier")] public string Specifier { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("target")] public string? Target { get; set; }
}

public sealed class FunctionOutput
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("qualname")] public string Qualname { get; set; } = "";
    [JsonPropertyName("syntaxKind")] public string SyntaxKind { get; set; } = "";
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("endLine")] public int EndLine { get; set; }
    [JsonPropertyName("endColumn")] public int EndColumn { get; set; }
    [JsonPropertyName("complexity")] public int Complexity { get; set; }
    [JsonPropertyName("nesting")] public int Nesting { get; set; }
    [JsonPropertyName("deepestLine")] public int DeepestLine { get; set; }
}
