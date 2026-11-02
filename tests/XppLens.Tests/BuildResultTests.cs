namespace XppLens.Tests;

/// <summary>What a failed Visual Studio build leaves: BuildProjectResult.err.xml next to (or instead of) the regular result.</summary>
public sealed class BuildResultTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "xpplens-build-" + Guid.NewGuid().ToString("N"));

    public BuildResultTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    void Result(string file, string time, string severity, string path, string message) =>
        File.WriteAllText(Path.Combine(_dir, file), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Diagnostics GenerationTime="{time}">
              <Items>
                <Diagnostic>
                  <DiagnosticType>Compile</DiagnosticType>
                  <Severity>{severity}</Severity>
                  <Path>{path}</Path>
                  <Line>3</Line>
                  <Column>5</Column>
                  <Message>{message}</Message>
                </Diagnostic>
              </Items>
            </Diagnostics>
            """);

    [Fact]
    public void Newer_err_file_is_the_failed_build()
    {
        Result("BuildProjectResult.xml", "2026-10-01T10:00:00Z", "Warning", "dynamics://Class/A", "old warning");
        Result("BuildProjectResult.err.xml", "2026-10-02T10:00:00Z", "Fatal", "dynamics://Class/B", "';' expected.");

        var b = Queries.ReadPackageBuild(_dir, "Contoso");
        Assert.True(b.Project!.Failed);
        Assert.Equal("project build FAILED", b.Project.Title);
        Assert.Equal(["';' expected."], b.Project.Items.Select(d => d.Message));
        // A failed build compiled nothing, and there is no DLL here: no known compile at all.
        Assert.Null(b.Last);
    }

    [Fact]
    public void Err_file_of_the_same_build_adds_to_it()
    {
        Result("BuildProjectResult.xml", "2026-10-02T10:00:00Z", "Warning", "dynamics://Class/A", "a warning");
        Result("BuildProjectResult.err.xml", "2026-10-02T10:00:30Z", "Error", "dynamics://Class/B", "'identifier' expected.");

        var b = Queries.ReadPackageBuild(_dir, "Contoso");
        Assert.True(b.Project!.Failed);
        Assert.Equal(2, b.Project.Items.Count);
    }

    [Fact]
    public void Older_err_file_is_a_past_failure()
    {
        Result("BuildProjectResult.xml", "2026-11-02T16:00:00Z", "Warning", "dynamics://Class/A", "a warning");
        Result("BuildProjectResult.err.xml", "2026-10-13T16:02:00Z", "Fatal", "dynamics://Class/B", "';' expected.");

        var b = Queries.ReadPackageBuild(_dir, "Contoso");
        Assert.False(b.Project!.Failed);
        Assert.Equal(["a warning"], b.Project.Items.Select(d => d.Message));
        Assert.Equal("project build", b.LastKind);
    }
}
