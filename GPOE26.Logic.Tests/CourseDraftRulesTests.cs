using GPOE26.UI.Services;

namespace GPOE26.Logic.Tests;

public class CourseDraftRulesTests
{
    [Fact]
    public void Missing_title_and_subject_get_editable_placeholders()
    {
        var metadata = CourseDraftRules.NormalizeMetadata(null, " ");

        Assert.Equal(CourseDraftRules.Untitled, metadata.Title);
        Assert.Equal(CourseDraftRules.Unclassified, metadata.Subject);
    }

    [Fact]
    public void Supplied_metadata_is_trimmed_without_rewriting_it()
    {
        var metadata = CourseDraftRules.NormalizeMetadata("  Notes  ", "  Biology  ");

        Assert.Equal("Notes", metadata.Title);
        Assert.Equal("Biology", metadata.Subject);
    }
}
