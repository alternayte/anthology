using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public class DiaryPageHintTests
{
    private const string HintText = "Each entry is one title that you finished.";

    [Fact]
    public void Diary_page_renders_hint_under_heading_outside_empty_state()
    {
        var source = File.ReadAllText(FindDiaryPagePath());

        var heading = ">Diary</h1>";
        var headingIndex = source.IndexOf(heading, StringComparison.Ordinal);
        headingIndex
            .Should()
            .BeGreaterThanOrEqualTo(0, "the diary page should have a Diary heading");

        var hintMatch = Regex.Match(source, $@"<p\b[^>]*>\s*{Regex.Escape(HintText)}\s*</p>");
        hintMatch.Success.Should().BeTrue("the diary page should render the exact hint line");

        hintMatch
            .Index.Should()
            .BeGreaterThan(headingIndex, "the hint should appear beneath the Diary heading");

        var betweenHeadingAndHint = source[(headingIndex + heading.Length)..hintMatch.Index];
        betweenHeadingAndHint
            .Should()
            .MatchRegex(@"^\s*$", "the hint should appear directly beneath the Diary heading");

        var emptyStateIndex = source.IndexOf(
            "!isLoading && entries.length === 0",
            StringComparison.Ordinal
        );
        emptyStateIndex.Should().BeGreaterThan(0, "the empty state conditional should exist");
        hintMatch
            .Index.Should()
            .BeLessThan(
                emptyStateIndex,
                "the hint should be rendered outside the empty-state conditional"
            );
    }

    private static string FindDiaryPagePath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "src",
                "Anthology",
                "ClientApp",
                "src",
                "routes",
                "diary.tsx"
            );
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            "Could not locate src/Anthology/ClientApp/src/routes/diary.tsx from the test output directory."
        );
    }
}
