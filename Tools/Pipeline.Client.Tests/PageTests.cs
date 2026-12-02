using System.Text.RegularExpressions;

namespace Pipeline.Client.Tests;

/// <summary>
/// Guards on Pipeline Explorer's page files for bugs that came back as layout or wiring, not logic.
/// They read the files from the source tree.
/// </summary>
public class PageTests
{
    static readonly string Root = FindWwwroot();

    static string FindWwwroot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "PipelineExplorer", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("PipelineExplorer/wwwroot");
    }

    static string Read(string name) => File.ReadAllText(Path.Combine(Root, name));

    static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, @"(?m)^\s*" + Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        Assert.True(m.Success, $"no rule for {selector}");
        return m.Groups[1].Value;
    }

    [Fact]
    public void Body_CapsItsColumnToTheWindow()
    {
        // Without it the page grid grew to the asset panel's content, so the panel shrank and grew on every selection.
        Assert.Contains("grid-template-columns: minmax(0, 1fr)", Rule(Read("app.css"), "body"));
    }

    [Fact]
    public void Views_CanShrinkBelowTheirContent() =>
        Assert.Contains("min-width: 0", Rule(Read("app.css"), ".view"));

    [Fact]
    public void Config_HasTheCommentsToken()
    {
        var html = Read("index.html");
        foreach (var id in new[] { "cfgCollabToken", "collabToken", "forgetCollabToken" })
            Assert.Contains($"id=\"{id}\"", html);
        var js = Read("app.js");
        Assert.Contains("$(\"collabToken\").addEventListener", js);
        Assert.Contains("\"/api/collab-token\"", js);
    }

    [Fact]
    public void Config_HasNoStartServiceButton() =>
        // 1.0 starts the project service by itself; the button was removed.
        Assert.DoesNotContain("id=\"startService\"", Read("index.html"));

    [Fact]
    public void Tabs_HaveNoNewExample() =>
        Assert.DoesNotContain("New example", Read("index.html") + Read("app.js"));
}
