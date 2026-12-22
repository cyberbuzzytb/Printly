using System.Text;

namespace Printly.Core.Tests;

public class HomePageTests
{
    [Fact]
    public void ShowsPrintersSafelyAndOnlyLinksWhatIsOn()
    {
        var printer = Ipp.Color with { DisplayName = "<b>Den</b>", StatusMessage = "Out of paper" };
        string plain = Encoding.UTF8.GetString(HomePage.Render([printer], false, false)), all = Encoding.UTF8.GetString(HomePage.Render([printer], true, true));
        Assert.Contains("&lt;b&gt;Den&lt;/b&gt;", plain);
        Assert.Contains("Out of paper", plain);
        Assert.DoesNotContain("href=\"/scan\"", plain);
        Assert.DoesNotContain("href=\"/flip\"", plain);
        Assert.Contains("href=\"/scan\"", all);
        Assert.Contains("href=\"/flip\"", all);
    }
}
