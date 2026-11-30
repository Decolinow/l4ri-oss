namespace Lari.AI.Testing.Http;

/// <summary>Reads fixture files copied to the <c>Fixtures</c> folder of the test output.</summary>
public static class FixtureFile
{
    /// <summary>Reads a fixture as text.</summary>
    public static string ReadText(string relativePath) => File.ReadAllText(Resolve(relativePath));

    /// <summary>Reads a fixture as bytes.</summary>
    public static byte[] ReadBytes(string relativePath) => File.ReadAllBytes(Resolve(relativePath));

    private static string Resolve(string relativePath)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", relativePath);
}
