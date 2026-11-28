using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Archify.RoslynHelper;

// Archify Roslyn helper: one JSON document on stdin, one on stdout.
// Input carries captured source bytes and the declared project structure;
// output carries compiler-bound references and function measurements.
// There is no console interaction beyond the protocol: diagnostics go to
// stderr as a single JSON object and the exit code is 2 on protocol failure.

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = null,
    WriteIndented = false,
};

try
{
    var inputText = Console.In.ReadToEnd();
    var input = JsonSerializer.Deserialize<HelperInput>(inputText);
    if (input == null)
    {
        Fail("input-null", "The input document deserialized to null.");
        return 2;
    }
    var output = new Extractor().Run(input);
    Console.Out.Write(JsonSerializer.Serialize(output, jsonOptions));
    return 0;
}
catch (JsonException error)
{
    Fail("input-invalid-json", error.Message);
    return 2;
}
catch (Exception error)
{
    Fail("helper-failure", error.GetType().Name + ": " + error.Message);
    return 2;
}

static void Fail(string code, string message)
{
    var payload = JsonSerializer.Serialize(new { error = code, message });
    Console.Error.WriteLine(payload);
}
