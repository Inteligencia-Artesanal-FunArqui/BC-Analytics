using System.Text.RegularExpressions;
using Xunit;

namespace Analytics.Tests;

/// <summary>Guard: generic catch blocks in controllers must not put the exception message in the response.</summary>
public class NoExceptionLeakTests
{
    private static string ApiDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var api = Directory.GetDirectories(dir.FullName, "*.API").FirstOrDefault();
            if (api != null) return api;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("API project directory not found");
    }

    [Fact]
    public void Generic_catch_blocks_do_not_return_exception_messages()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(ApiDir(), "*Controller*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                              && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!Regex.IsMatch(lines[i], @"catch\s*\(\s*Exception\s+(\w+)")) continue;
                var name = Regex.Match(lines[i], @"catch\s*\(\s*Exception\s+(\w+)").Groups[1].Value;
                var depth = 0; var started = false;
                for (var j = i; j < lines.Length; j++)
                {
                    depth += lines[j].Count(c => c == '{') - lines[j].Count(c => c == '}');
                    if (lines[j].Contains('{')) started = true;
                    var isLog = Regex.IsMatch(lines[j], @"[Ll]og|Console\.");
                    if (!isLog && lines[j].Contains(name + ".Message"))
                        offenders.Add($"{Path.GetFileName(file)}:{j + 1}");
                    if (started && depth <= 0) break;
                }
            }
        }
        Assert.Empty(offenders);
    }
}
