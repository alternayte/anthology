using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Anthology.Tests;

public class DiaryPageHintTests
{
    private const string HintText = "Each entry is one title that you finished.";
    private const string AddEntryHintText = "Add an entry from the page of a title.";
    private const string OpenTitleHintText = "Open the title to see its details.";
    private const string EmptyStateActivityText =
        "Your activity will appear here as you track media.";
    private const string EmptyStateSearchText = "Search for a title to start.";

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

    [Fact]
    public void Diary_page_renders_add_entry_hint_beneath_existing_hint_with_same_text_style()
    {
        var source = File.ReadAllText(FindDiaryPagePath());

        var firstHintMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(HintText)}\s*</p>"
        );
        firstHintMatch
            .Success.Should()
            .BeTrue("the diary page should render the existing hint line");

        var addEntryHintMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(AddEntryHintText)}\s*</p>"
        );
        addEntryHintMatch
            .Success.Should()
            .BeTrue("the diary page should render the add-entry hint line");

        addEntryHintMatch
            .Index.Should()
            .BeGreaterThan(
                firstHintMatch.Index,
                "the add-entry hint should appear beneath the existing hint"
            );

        var betweenHints = source[
            (firstHintMatch.Index + firstHintMatch.Length)..addEntryHintMatch.Index
        ];
        betweenHints
            .Should()
            .MatchRegex(
                @"^\s*$",
                "the add-entry hint should appear directly beneath the existing hint"
            );

        var addEntryStyles = ExtractTextStyleClasses(addEntryHintMatch.Groups[1].Value);
        addEntryStyles
            .Should()
            .Be(
                ExtractTextStyleClasses(firstHintMatch.Groups[1].Value),
                "the add-entry hint should use the same text style as the line above it"
            );
        addEntryStyles.Should().Contain("text-[0.8125rem]").And.Contain("text-text-muted");

        var emptyStateIndex = source.IndexOf(
            "!isLoading && entries.length === 0",
            StringComparison.Ordinal
        );
        emptyStateIndex.Should().BeGreaterThan(0, "the empty state conditional should exist");
        addEntryHintMatch
            .Index.Should()
            .BeLessThan(
                emptyStateIndex,
                "the add-entry hint should be rendered outside the empty-state conditional"
            );
    }

    [Fact]
    public void Diary_page_renders_open_title_hint_beneath_add_entry_hint_with_same_text_style()
    {
        var source = File.ReadAllText(FindDiaryPagePath());

        var addEntryHintMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(AddEntryHintText)}\s*</p>"
        );
        addEntryHintMatch
            .Success.Should()
            .BeTrue("the diary page should render the add-entry hint line");

        var openTitleHintMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(OpenTitleHintText)}\s*</p>"
        );
        openTitleHintMatch
            .Success.Should()
            .BeTrue("the diary page should render the open-title hint line");

        openTitleHintMatch
            .Index.Should()
            .BeGreaterThan(
                addEntryHintMatch.Index,
                "the open-title hint should appear beneath the add-entry hint"
            );

        var betweenHints = source[
            (addEntryHintMatch.Index + addEntryHintMatch.Length)..openTitleHintMatch.Index
        ];
        betweenHints
            .Should()
            .MatchRegex(
                @"^\s*$",
                "the open-title hint should appear directly beneath the add-entry hint"
            );

        var openTitleStyles = ExtractTextStyleClasses(openTitleHintMatch.Groups[1].Value);
        openTitleStyles
            .Should()
            .Be(
                ExtractTextStyleClasses(addEntryHintMatch.Groups[1].Value),
                "the open-title hint should use the same text style as the line above it"
            );
        openTitleStyles.Should().Contain("text-[0.8125rem]").And.Contain("text-text-muted");

        var emptyStateIndex = source.IndexOf(
            "!isLoading && entries.length === 0",
            StringComparison.Ordinal
        );
        emptyStateIndex.Should().BeGreaterThan(0, "the empty state conditional should exist");
        openTitleHintMatch
            .Index.Should()
            .BeLessThan(
                emptyStateIndex,
                "the open-title hint should be rendered outside the empty-state conditional"
            );
    }

    [Fact]
    public void Diary_page_empty_state_renders_search_hint_beneath_activity_line_with_same_text_style()
    {
        var source = File.ReadAllText(FindDiaryPagePath());

        var activityMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(EmptyStateActivityText)}\s*</p>"
        );
        activityMatch
            .Success.Should()
            .BeTrue("the diary page should render the empty-state activity line");

        var searchMatch = Regex.Match(
            source,
            $@"<p\b([^>]*)>\s*{Regex.Escape(EmptyStateSearchText)}\s*</p>"
        );
        searchMatch
            .Success.Should()
            .BeTrue("the diary page should render the empty-state search hint line");

        searchMatch
            .Index.Should()
            .BeGreaterThan(
                activityMatch.Index,
                "the search hint should appear beneath the activity line"
            );

        var betweenLines = source[(activityMatch.Index + activityMatch.Length)..searchMatch.Index];
        betweenLines
            .Should()
            .MatchRegex(
                @"^\s*$",
                "the search hint should appear directly beneath the activity line"
            );

        var searchStyles = ExtractTextStyleClasses(searchMatch.Groups[1].Value);
        searchStyles
            .Should()
            .Be(
                ExtractTextStyleClasses(activityMatch.Groups[1].Value),
                "the search hint should use the same text style as the line above it"
            );
        searchStyles.Should().Contain("text-[0.8125rem]").And.Contain("text-text-muted");

        var emptyStateIndex = source.IndexOf(
            "!isLoading && entries.length === 0",
            StringComparison.Ordinal
        );
        emptyStateIndex.Should().BeGreaterThan(0, "the empty state conditional should exist");
        var emptyStateEnd = source.IndexOf(")}", emptyStateIndex, StringComparison.Ordinal);
        emptyStateEnd
            .Should()
            .BeGreaterThan(
                emptyStateIndex,
                "the empty-state conditional should have a closing delimiter"
            );
        searchMatch
            .Index.Should()
            .BeGreaterThan(
                emptyStateIndex,
                "the search hint should be rendered inside the empty-state conditional"
            );
        searchMatch
            .Index.Should()
            .BeLessThan(
                emptyStateEnd,
                "the search hint should be rendered inside the empty-state conditional"
            );
    }

    private static string ExtractTextStyleClasses(string paragraphAttributes)
    {
        var match = Regex.Match(paragraphAttributes, "className=\"([^\"]*)\"");
        match.Success.Should().BeTrue("the hint line should have a className");

        return string.Join(
            " ",
            match
                .Groups[1]
                .Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(c => c.StartsWith("text-", StringComparison.Ordinal))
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
