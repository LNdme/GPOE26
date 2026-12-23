using System.Text.Json;
using System.Text.Json.Serialization;
using User.DTOs;
using User.Endpoints;
using User.Model;

namespace GPOE26.Logic.Tests;

public class RecommendationProfileTests
{
    [Fact]
    public void Explicit_document_types_and_interests_are_saved_without_truncation()
    {
        var user = NewUser();
        var request = new EditProfileRequest(
            null,
            RecommendationDocumentTypes: ["article", "memoir"],
            RecommendationInterests: ["quantum optics", "scientific history"]);

        Assert.Null(ProfileRules.Apply(user, request));
        Assert.Equal(["article", "memoir"], user.RecommendationDocumentTypes);
        Assert.Equal(["quantum optics", "scientific history"], user.RecommendationInterests);

        var profile = new UserProfileDto(user);
        Assert.Equal(user.RecommendationDocumentTypes, profile.RecommendationDocumentTypes);
        Assert.Equal(user.RecommendationInterests, profile.RecommendationInterests);
    }

    [Fact]
    public void Recommendation_preferences_reject_overlong_lists_items_duplicates_and_unknown_document_types()
    {
        Assert.NotNull(ProfileRules.Apply(NewUser(), new EditProfileRequest(
            null,
            RecommendationInterests: Enumerable.Range(1, 13).Select(i => $"theme-{i}").ToList())));
        Assert.NotNull(ProfileRules.Apply(NewUser(), new EditProfileRequest(
            null,
            RecommendationInterests: [new string('x', 81)])));
        Assert.NotNull(ProfileRules.Apply(NewUser(), new EditProfileRequest(
            null,
            RecommendationInterests: ["quantum", "QUANTUM"])));
        Assert.NotNull(ProfileRules.Apply(NewUser(), new EditProfileRequest(
            null,
            RecommendationDocumentTypes: ["conversation"])));
    }

    [Fact]
    public void Historical_profile_payloads_deserialize_with_new_preferences_unset()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        var oldPayload = """{"id":"d5c6e070-efbc-49ef-a17e-1a9c11d46ff2","username":"legacy","role":"Student"}""";

        var profile = JsonSerializer.Deserialize<GPOE26.UI.Models.UserProfile>(oldPayload, options)!;

        Assert.Null(profile.RecommendationDocumentTypes);
        Assert.Null(profile.RecommendationInterests);
    }

    [Fact]
    public void Interaction_storage_requires_opt_in_and_explicit_valid_signals()
    {
        var withoutOptIn = new RecordRecommendationInteractionRequest(
            RecommendationCatalog.Arxiv,
            "2401.00001",
            RecommendationAction.Viewed,
            null,
            UseHistory: false);
        var malformedFeedback = withoutOptIn with
        {
            UseHistory = true,
            Action = RecommendationAction.Feedback
        };

        Assert.Contains("activation explicite", RecommendationRules.Validate(withoutOptIn));
        Assert.NotNull(RecommendationRules.Validate(malformedFeedback));
        Assert.Null(RecommendationRules.Validate(withoutOptIn with { UseHistory = true }));
    }

    [Fact]
    public void Persistent_history_opt_in_is_default_off_and_changes_explicitly()
    {
        var user = NewUser();
        Assert.False(user.RecommendationHistoryEnabled);
        Assert.Null(ProfileRules.Apply(user, new EditProfileRequest(
            null,
            RecommendationHistoryEnabled: true)));
        Assert.True(user.RecommendationHistoryEnabled);
        Assert.Null(ProfileRules.Apply(user, new EditProfileRequest(
            null,
            RecommendationHistoryEnabled: false)));
        Assert.False(user.RecommendationHistoryEnabled);
    }

    private static AppUser NewUser() =>
        new() { Username = "reader", PasswordHash = "hash", Role = UserRole.Student };
}
