using System.Net.Http.Headers;
using GPOE26.UI.Models;

namespace GPOE26.UI.Services;

/// <summary>
/// Client HTTP de synchronisation de l'espace d'étude personnel (Web &amp; Windows) vers GPOE26.ApiService (/api/studio).
/// </summary>
public sealed class StudyStudioApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.Site)
{
    public Task<ApiResult<StudyStudioSyncEnvelope>> GetAsync() =>
        GetAsync<StudyStudioSyncEnvelope>("/api/studio");

    public Task<ApiResult<StudyStudioSyncEnvelope>> SyncAsync(StudyStudioSnapshot state, int? baseRevision = null) =>
        PutAsync<StudyStudioSyncEnvelope>("/api/studio", new { state, baseRevision });

    public Task<ApiResult<bool>> SaveNoteAsync(StudyNote note) =>
        PostAsync<bool>("/api/studio/notes", new
        {
            id = note.Id,
            notebookId = note.NotebookId,
            title = note.Title,
            content = note.Content,
            status = note.Status,
            sourceTitle = note.SourceTitle,
            sourceRef = note.SourceRef,
            sourceHref = note.SourceHref,
            linkedProjectId = note.LinkedProjectId,
            createdByAgent = note.CreatedByAgent
        });

    public Task<ApiResult<bool>> DeleteNoteAsync(string noteId) =>
        DeleteAsync<bool>($"/api/studio/notes/{Uri.EscapeDataString(noteId)}");

    public Task<ApiResult<List<StudyDocumentSummary>>> ListDocumentsAsync() =>
        GetAsync<List<StudyDocumentSummary>>("/api/studio/documents");

    public Task<ApiResult<StudyDocumentDetail>> GetDocumentAsync(Guid docId) =>
        GetAsync<StudyDocumentDetail>($"/api/studio/documents/{docId:D}");

    public Task<ApiResult<bool>> DeleteDocumentAsync(Guid docId) =>
        DeleteAsync<bool>($"/api/studio/documents/{docId:D}");

    public Task<string?> GetDocumentFileDataUrlAsync(Guid docId) =>
        DataUrlAsync($"/api/studio/documents/{docId:D}/file");

    public Task<ApiResult<StudyDocumentDetail>> UploadDocumentAsync(
        string fileName,
        string contentType,
        byte[] bytes,
        string? title = null,
        string? collection = null,
        string? linkedProjectId = null)
    {
        var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        form.Add(fileContent, "file", fileName);
        if (!string.IsNullOrWhiteSpace(title))
            form.Add(new StringContent(title.Trim()), "title");
        if (!string.IsNullOrWhiteSpace(collection))
            form.Add(new StringContent(collection.Trim()), "collection");
        if (!string.IsNullOrWhiteSpace(linkedProjectId))
            form.Add(new StringContent(linkedProjectId.Trim()), "linkedProjectId");
        return SendAsync<StudyDocumentDetail>(HttpMethod.Post, "/api/studio/documents/upload", form);
    }
}

/// <summary>
/// Client HTTP des assistants structurés de l'espace d'étude (Atelier projet, lecture documentaire &amp; synthèse de notes) vers le service Chat.
/// </summary>
public sealed class StudyAgentApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.Chat)
{
    public Task<ApiResult<ProjectAssistResult>> AssistProjectAsync(
        StudyProject project,
        IReadOnlyList<StudyNote> linkedNotes,
        string prompt,
        string? model = null)
    {
        var body = new
        {
            projectId = project.Id,
            projectTitle = project.Title,
            domain = project.Domain,
            kind = project.Kind,
            goal = project.Goal,
            currentMilestone = project.CurrentMilestone,
            prompt,
            steps = project.Steps.OrderBy(s => s.Order).Select(s => new
            {
                order = s.Order,
                title = s.Title,
                status = s.Status,
                description = s.Description
            }).ToList(),
            linkedNotes = linkedNotes.Take(6).Select(n => new
            {
                title = n.Title,
                content = n.Content,
                sourceRef = n.SourceRef
            }).ToList(),
            sources = project.Sources.Take(10).Select(src => new
            {
                title = src.Title,
                kind = src.Kind,
                reference = src.Reference
            }).ToList(),
            model
        };
        return PostAsync<ProjectAssistResult>("/tutor/projects/assist", body);
    }

    public Task<ApiResult<ProposeNoteResult>> ProposeStudyNoteAsync(
        string documentTitle,
        string? documentRef = null,
        string? contextExcerpt = null,
        string? instruction = null,
        string? model = null)
    {
        var body = new
        {
            documentTitle,
            documentRef,
            contextExcerpt,
            instruction,
            model
        };
        return PostAsync<ProposeNoteResult>("/tutor/studio/propose-note", body);
    }

    public Task<ApiResult<AskDocumentResult>> AskDocumentAsync(
        StudyDocumentDetail doc,
        string question,
        int? activePage = null,
        string? quotedExcerpt = null,
        string? linkedProjectTitle = null,
        IReadOnlyList<DocumentAskTurn>? history = null,
        string? model = null)
    {
        var body = new
        {
            documentTitle = doc.Title,
            fileName = doc.FileName,
            collection = doc.Collection,
            pageCount = doc.PageCount,
            extractedText = doc.ExtractedText,
            question,
            activePage,
            quotedExcerpt,
            linkedProjectTitle,
            history = history?.TakeLast(6).Select(h => new { role = h.Role, content = h.Content }).ToList(),
            model
        };
        return PostAsync<AskDocumentResult>("/tutor/studio/ask-document", body);
    }
}
