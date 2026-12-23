using System.Collections.Concurrent;
using System.Text.Json;
using GPOE26.UI.Models;
using GPOE26.UI.Services.Offline;

namespace GPOE26.Logic.Tests;

public sealed class OfflineLibraryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly InMemoryOfflineStore _store = new();
    private readonly OfflineLibraryManager _library;

    public OfflineLibraryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"gpoe26-offline-test-{Guid.NewGuid():N}");
        _library = new OfflineLibraryManager(_store, _tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Discovery_feed_is_cached_and_falls_back_to_latest_when_offline()
    {
        var userId = Guid.NewGuid();
        var paper = SamplePaper("2612.10001");
        var result = new ExplorerSearchResult(
            [paper],
            "for-you",
            null,
            new Dictionary<string, string> { [paper.Id] = "Pertinent pour votre recherche." });

        await _library.SaveDiscoveryFeedAsync(userId, "transformers", "for-you", result);

        var exact = await _library.GetDiscoveryFeedAsync(userId, "transformers", "for-you");
        Assert.NotNull(exact);
        Assert.Single(exact.Result.Papers);
        Assert.Equal("2612.10001", exact.Result.Papers[0].Id);

        var fallback = await _library.GetDiscoveryFeedAsync(userId, "unseen query", "latest");
        Assert.NotNull(fallback);
        Assert.Equal("transformers", fallback.Query);
    }

    [Fact]
    public async Task Article_figure_and_pdf_are_stored_on_disk_and_removed_when_article_is_deleted()
    {
        var userId = Guid.NewGuid();
        var paper = SamplePaper("2612.20002");

        await _library.RecordArticleOpenedAsync(userId, paper, "Très récent", savedByUser: true);
        var withFig = await _library.SaveArticleFigureAsync(userId, paper, new byte[2048], "image/png");
        var withPdf = await _library.SaveArticlePdfAsync(userId, paper, new byte[8192]);

        Assert.NotNull(withFig?.LocalFigureRelativePath);
        Assert.NotNull(withPdf?.LocalPdfRelativePath);
        Assert.True(withPdf.HasLocalFigure);
        Assert.True(withPdf.HasLocalPdf);
        Assert.True(withPdf.TotalBytes >= 2048 + 8192);

        var figFullPath = Path.Combine(_tempDir, withPdf.LocalFigureRelativePath!.Replace('/', Path.DirectorySeparatorChar));
        var pdfFullPath = Path.Combine(_tempDir, withPdf.LocalPdfRelativePath!.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(figFullPath));
        Assert.True(File.Exists(pdfFullPath));
        Assert.StartsWith("https://offline.gpoe26.local/", OfflineLibraryManager.ToOfflineUrl(withPdf.LocalPdfRelativePath));

        var summaryBefore = await _library.GetSummaryAsync(userId);
        Assert.Single(summaryBefore.Articles);

        var deleted = await _library.DeleteArticleAsync(userId, paper.Id);
        Assert.True(deleted);
        Assert.False(File.Exists(figFullPath));
        Assert.False(File.Exists(pdfFullPath));
        Assert.Null(await _library.GetArticleAsync(userId, paper.Id));

        var summaryAfter = await _library.GetSummaryAsync(userId);
        Assert.Empty(summaryAfter.Articles);
        Assert.Equal(0, summaryAfter.TotalBytes);
    }

    [Fact]
    public async Task Selective_deletion_can_remove_only_agent_explanations_or_only_document_or_both()
    {
        var userId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var course = SampleCourse(courseId);
        var convo = SampleConversation(courseId);

        await _store.PutRecordAsync(userId, OfflineLibraryManager.CourseCacheKey(courseId), course);
        await _store.PutRecordAsync(userId, OfflineLibraryManager.TutorCacheKey(courseId), convo);

        await _library.RecordCourseOpenedAsync(userId, course, convo);
        var withPdf = await _library.SaveCourseSourcePdfAsync(userId, course, sourceId, new byte[4096]);
        var pdfFullPath = Path.Combine(_tempDir, withPdf.LocalPdfRelativePaths[0].Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(pdfFullPath));

        // 1. Supprimer uniquement les explications de l'agent -> le document et son PDF restent !
        await _library.DeleteAgentExplanationsAsync(userId, courseId);
        Assert.Null(await _store.GetRecordAsync<TutorConversation>(userId, OfflineLibraryManager.TutorCacheKey(courseId)));
        Assert.NotNull(await _store.GetRecordAsync<CourseDetail>(userId, OfflineLibraryManager.CourseCacheKey(courseId)));
        Assert.True(File.Exists(pdfFullPath));

        var afterAgentDelete = await _library.GetSummaryAsync(userId);
        Assert.Single(afterAgentDelete.Courses);
        Assert.True(afterAgentDelete.Courses[0].HasLocalDocument);
        Assert.False(afterAgentDelete.Courses[0].HasAgentExplanations);

        // 2. Réenregistrer des explications puis supprimer uniquement le document (garder les explications IA)
        await _store.PutRecordAsync(userId, OfflineLibraryManager.TutorCacheKey(courseId), convo);
        await _library.RecordAgentExplanationsAsync(userId, courseId, course.Title, course.Subject, convo);
        await _library.DeleteCourseDocumentAsync(userId, courseId, alsoDeleteAgentExplanations: false);

        Assert.Null(await _store.GetRecordAsync<CourseDetail>(userId, OfflineLibraryManager.CourseCacheKey(courseId)));
        Assert.False(File.Exists(pdfFullPath));
        Assert.NotNull(await _store.GetRecordAsync<TutorConversation>(userId, OfflineLibraryManager.TutorCacheKey(courseId)));

        var afterDocDelete = await _library.GetSummaryAsync(userId);
        Assert.Single(afterDocDelete.Courses);
        Assert.False(afterDocDelete.Courses[0].HasLocalDocument);
        Assert.True(afterDocDelete.Courses[0].HasAgentExplanations);

        // 3. Supprimer document + explications IA ensemble -> plus aucune entrée
        await _library.DeleteCourseDocumentAsync(userId, courseId, alsoDeleteAgentExplanations: true);
        Assert.Null(await _store.GetRecordAsync<TutorConversation>(userId, OfflineLibraryManager.TutorCacheKey(courseId)));
        Assert.Empty((await _library.GetSummaryAsync(userId)).Courses);
    }

    [Fact]
    public async Task Clear_all_isolates_users_and_sanitizes_malicious_paper_ids()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var malicious = SamplePaper("../../etc/passwd");

        var saved = await _library.SaveArticlePdfAsync(alice, malicious, new byte[512]);
        await _library.SaveArticlePdfAsync(bob, SamplePaper("2612.99999"), new byte[512]);

        Assert.NotNull(saved?.LocalPdfRelativePath);
        Assert.DoesNotContain("..", saved.LocalPdfRelativePath);
        var resolved = Path.GetFullPath(Path.Combine(_tempDir, saved.LocalPdfRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        Assert.StartsWith(Path.GetFullPath(_tempDir), resolved, StringComparison.OrdinalIgnoreCase);

        await _library.ClearAllOfflineDataAsync(alice);
        Assert.Equal(0, (await _library.GetSummaryAsync(alice)).TotalItems);
        Assert.Equal(1, (await _library.GetSummaryAsync(bob)).TotalItems);
    }

    [Fact]
    public void DesktopOfflinePages_escapes_untrusted_text_and_renders_offline_controls()
    {
        var paper = SamplePaper("2612.30003") with { Title = "Paper <script>alert(1)</script>" };
        var entry = new OfflineArticleEntry(
            paper,
            "Recommandé",
            SavedByUser: true,
            LocalFigureRelativePath: "u/papers/fig.png",
            LocalPdfRelativePath: "u/papers/p.pdf",
            TotalBytes: 12_500,
            SavedAt: DateTime.UtcNow,
            LastOpenedAt: DateTime.UtcNow);

        var html = DesktopOfflinePages.ArticleReader(entry, isOnline: false, downloadingPdf: false);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("https://offline.gpoe26.local/u/papers/p.pdf", html);
        Assert.Contains("offline-delete-article", html);
        Assert.Contains("article-ask-agent", html);

        var courseEntry = new OfflineCourseEntry(
            Guid.NewGuid(),
            "Physique quantique",
            "Physique",
            HasLocalDocument: true,
            LocalPdfRelativePaths: ["u/courses/c/s.pdf"],
            AgentMessageCount: 6,
            DocumentBytes: 250_000,
            AgentBytes: 14_000,
            LastOpenedAt: DateTime.UtcNow);

        var libraryHtml = DesktopOfflinePages.OfflineLibrary(
            new OfflineLibrarySummary([entry], [courseEntry], 276_500),
            isOnline: false);

        Assert.Contains("offline-delete-agent", libraryHtml);
        Assert.Contains("offline-delete-course-only", libraryHtml);
        Assert.Contains("offline-delete-course-all", libraryHtml);
        Assert.Contains("offline-clear-all", libraryHtml);
    }

    private static ExplorerPaper SamplePaper(string id) => new(
        id,
        "Looped Vision Models",
        ["Alice Dupont", "Bob Martin"],
        "A concise abstract about vision models.",
        DateTimeOffset.UtcNow,
        $"https://arxiv.org/abs/{id}",
        $"https://arxiv.org/html/{id}/x1.png");

    private static CourseDetail SampleCourse(Guid id) => new(
        id,
        "Thermodynamique",
        "Physique",
        "Notes de cours",
        CourseContentType.Pdf,
        "dU = dQ + dW",
        "/uploads/thermo.pdf",
        [new CourseSection(Guid.NewGuid(), CourseSectionType.Paragraph, "dU = dQ + dW", 0, 1)],
        DateTime.UtcNow,
        DateTime.UtcNow,
        CourseStatus.Draft,
        [],
        Guid.NewGuid(),
        "Done");

    private static TutorConversation SampleConversation(Guid courseId) => new(
        Guid.NewGuid(),
        courseId,
        "Thermodynamique",
        [
            new TutorMessage(Guid.NewGuid(), "user", "Explique l'entropie", null, false, DateTime.UtcNow),
            new TutorMessage(Guid.NewGuid(), "assistant", "L'entropie mesure le désordre microscopique.", null, false, DateTime.UtcNow, "nemotron")
        ]);

    private sealed class InMemoryOfflineStore : IOfflineKeyValueStore
    {
        private readonly ConcurrentDictionary<(Guid UserId, string Key), (string Json, DateTime SavedAt)> _data = new();
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public Task<OfflineRecord<T>?> GetRecordAsync<T>(Guid userId, string key)
        {
            if (!_data.TryGetValue((userId, key), out var item))
                return Task.FromResult<OfflineRecord<T>?>(null);
            var val = JsonSerializer.Deserialize<T>(item.Json, Json);
            return Task.FromResult(val is null ? null : new OfflineRecord<T>(val, item.SavedAt));
        }

        public Task PutRecordAsync<T>(Guid userId, string key, T value)
        {
            _data[(userId, key)] = (JsonSerializer.Serialize(value, Json), DateTime.UtcNow);
            return Task.CompletedTask;
        }

        public Task DeleteRecordAsync(Guid userId, string key)
        {
            _data.TryRemove((userId, key), out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListKeysByPrefixAsync(Guid userId, string prefix)
        {
            IReadOnlyList<string> keys = _data.Keys
                .Where(k => k.UserId == userId && k.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(k => k.Key)
                .ToList();
            return Task.FromResult(keys);
        }

        public Task DeleteByPrefixAsync(Guid userId, string prefix)
        {
            foreach (var k in _data.Keys.Where(k => k.UserId == userId && k.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                _data.TryRemove(k, out _);
            return Task.CompletedTask;
        }
    }
}
