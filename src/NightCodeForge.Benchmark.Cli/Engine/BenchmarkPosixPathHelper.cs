namespace NightCodeForge.Benchmark.Cli.Engine;

/// <summary>
/// Normalizes POSIX-style workspace and sandbox paths by collapsing <c>.</c> and <c>..</c> segments.
/// </summary>
internal static class BenchmarkPosixPathHelper
{
    internal static string Canonicalize(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        bool isAbsolute = path.StartsWith('/');
        var stack = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..")
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                else if (!isAbsolute)
                {
                    stack.Add("..");
                }

                continue;
            }

            stack.Add(segment);
        }

        var joined = string.Join('/', stack);
        return isAbsolute ? "/" + joined : joined;
    }
}
