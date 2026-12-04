using Chat.Service;
using Cours.Model;
using Cours.Service;
using GPOE26.Workspaces.Abstractions;

namespace GPOE26.Logic.Tests;

public sealed class CourseSourceRulesTests
{
    [Fact]
    public void Photo_transcription_excludes_image_markdown_and_verification_links()
    {
        var text = CoursePhotoTranscription.ExtractText(
            "La vitesse vaut $v = d/t$.\n\n![Page 1](/uploads/cours/abc/fig-1.png)\n\n*[Voir la photo de la page 1](/uploads/cours/abc/fig-1.png)*");

        Assert.Equal("La vitesse vaut $v = d/t$.", text);
    }

    [Fact]
    public void Course_images_require_owner_access_in_the_active_workspace()
    {
        var ownerId = Guid.NewGuid();
        var workspaceId = Guid.NewGuid();
        var course = new Course
        {
            Title = "Cours privé",
            Subject = "Maths",
            OwnerId = ownerId,
            WorkspaceId = workspaceId,
        };
        var activeWorkspace = new WorkspaceTokenContext(workspaceId, WorkspaceKinds.Organization, new HashSet<string>());
        var otherWorkspace = new WorkspaceTokenContext(Guid.NewGuid(), WorkspaceKinds.Organization, new HashSet<string>());

        Assert.True(CourseImageAccessRules.IsOwnedInWorkspace(course, ownerId, activeWorkspace));
        Assert.False(CourseImageAccessRules.IsOwnedInWorkspace(course, Guid.NewGuid(), activeWorkspace));
        Assert.False(CourseImageAccessRules.IsOwnedInWorkspace(course, ownerId, otherWorkspace));
    }

    [Fact]
    public void Course_image_folder_must_belong_to_course_or_one_of_its_sources()
    {
        var course = new Course { Title = "Cours", Subject = "Maths" };
        var source = new CourseSource { CourseId = course.Id, Kind = CourseSourceKind.Photos, Title = "Photos" };
        course.Sources.Add(source);

        Assert.True(CourseImageAccessRules.BelongsToCourse(course, course.Id));
        Assert.True(CourseImageAccessRules.BelongsToCourse(course, source.Id));
        Assert.False(CourseImageAccessRules.BelongsToCourse(course, Guid.NewGuid()));
    }

    [Fact]
    public void Normalizes_equivalent_http_urls_before_duplicate_check()
    {
        var existing = new CourseSource
        {
            Kind = CourseSourceKind.Link,
            Title = "Page",
            Url = "HTTPS://Example.org:443/course/#section"
        };
        var candidate = new CourseSource
        {
            Kind = CourseSourceKind.Link,
            Title = "Page",
            Url = "https://example.org/course"
        };

        Assert.True(CourseSourceRules.IsDuplicate([existing], candidate));
    }

    [Fact]
    public void Does_not_treat_different_query_parameters_as_the_same_source()
    {
        Assert.False(CourseSourceRules.IsDuplicate(
            [new CourseSource { Kind = CourseSourceKind.Link, Title = "Page", Url = "https://example.org/course?id=1" }],
            new CourseSource { Kind = CourseSourceKind.Link, Title = "Page", Url = "https://example.org/course?id=2" }));
    }

    [Fact]
    public void Tutor_context_includes_each_source_with_its_attribution()
    {
        var course = new CourseRef(
            Guid.NewGuid(), "Cours", "Maths", null, "Notes personnelles", [],
            [new CourseSourceRef(2, "Chapitre", "https://example.org/chapter", null, "Texte source", null)]);

        var text = course.FullText();

        Assert.Contains("Notes personnelles", text);
        Assert.Contains("[Source : Chapitre — https://example.org/chapter]", text);
        Assert.Contains("Texte source", text);
    }

    [Fact]
    public void Tutor_context_does_not_present_untranscribed_photos_as_text()
    {
        var course = new CourseRef(
            Guid.NewGuid(), "Cours", "Maths", null, null, [],
            [new CourseSourceRef(1, "Photos", null, "photo-1.jpg", null, "![photo](/uploads/photo-1.jpg)")]);

        Assert.DoesNotContain("uploads/photo-1.jpg", course.FullText());
    }
}
