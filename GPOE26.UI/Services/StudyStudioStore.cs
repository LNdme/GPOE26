using System.Text.Json;
using GPOE26.UI.Models;
using Microsoft.JSInterop;

namespace GPOE26.UI.Services;

/// <summary>
/// Persistance locale de l'espace d'étude personnel (carnets, notes, projets, sessions, préférences d'interface).
/// Fonctionne immédiatement sans dépendre d'une migration backend ; les appels JS échouent silencieusement hors navigateur.
/// </summary>
public interface IStudyStudioStore
{
    event Action? Changed;

    Task<StudyStudioSnapshot> LoadAsync(Guid? userId = null);
    Task<StudyStudioSnapshot> SyncNowAsync(Guid? userId = null);
    Task SaveAsync(StudyStudioSnapshot snapshot, Guid? userId = null);

    Task<UiPreferences> GetPreferencesAsync(Guid? userId = null);
    Task SavePreferencesAsync(UiPreferences preferences, Guid? userId = null);

    Task<StudyNote> UpsertNoteAsync(StudyNote note, Guid? userId = null);
    Task DeleteNoteAsync(string noteId, Guid? userId = null);
    Task<StudyNotebook> CreateNotebookAsync(string title, string? description = null, Guid? userId = null);

    Task<StudyProject> UpsertProjectAsync(StudyProject project, Guid? userId = null);
    Task DeleteProjectAsync(string projectId, Guid? userId = null);

    Task<StudyAgentSession> RecordSessionAsync(StudyAgentSession session, Guid? userId = null);
    Task<StudyLibraryItem> AddLibraryItemAsync(StudyLibraryItem item, Guid? userId = null);
}

public sealed class BrowserStudyStudioStore(
    IJSRuntime js,
    StudyStudioApi? api = null,
    SessionState? session = null) : IStudyStudioStore, IAsyncDisposable
{
    private const string StoragePrefix = "gpoe26.studio.v1.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private IJSObjectReference? _module;
    private StudyStudioSnapshot? _cached;
    private string? _cachedKey;
    private string? _remoteSyncedKey;
    private int? _serverRevision;

    public event Action? Changed;

    private static string KeyFor(Guid? userId) =>
        $"{StoragePrefix}{(userId is { } id && id != Guid.Empty ? id.ToString("N") : "local")}";

    private async Task<IJSObjectReference?> ModuleAsync()
    {
        if (_module is not null) return _module;
        try
        {
            _module = await js.InvokeAsync<IJSObjectReference>("import", "./_content/GPOE26.UI/gpoe-app.js");
            return _module;
        }
        catch (JSDisconnectedException) { return null; }
        catch (JSException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private async Task WriteLocalCacheAsync(string key, StudyStudioSnapshot snapshot)
    {
        try
        {
            var raw = JsonSerializer.Serialize(snapshot, Json);
            await js.InvokeVoidAsync("localStorage.setItem", key, raw);
        }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (InvalidOperationException) { }
    }

    public async Task<StudyStudioSnapshot> LoadAsync(Guid? userId = null)
    {
        var key = KeyFor(userId);
        if (_cached is not null && _cachedKey == key)
        {
            if (_remoteSyncedKey != key && api is not null && session?.IsAuthenticated == true)
                return await PullRemoteAsync(key, _cached);
            return _cached;
        }

        StudyStudioSnapshot? loaded = null;
        var hadLocalCache = false;
        try
        {
            var raw = await js.InvokeAsync<string?>("localStorage.getItem", key);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                loaded = JsonSerializer.Deserialize<StudyStudioSnapshot>(raw, Json);
                hadLocalCache = loaded is not null;
            }
        }
        catch (JSDisconnectedException) { }
        catch (JSException) { }
        catch (InvalidOperationException) { }
        catch (JsonException) { }

        loaded ??= StudyStudioSnapshot.CreateDefault(isWindows: false);
        loaded = loaded with { Preferences = loaded.Preferences.Normalized(isWindows: false) };
        _cached = loaded;
        _cachedKey = key;

        if (api is not null && session?.IsAuthenticated == true)
            return await PullRemoteAsync(key, loaded, hadLocalCache);

        return loaded;
    }

    public Task<StudyStudioSnapshot> SyncNowAsync(Guid? userId = null)
    {
        _remoteSyncedKey = null;
        return LoadAsync(userId);
    }

    private async Task<StudyStudioSnapshot> PullRemoteAsync(string key, StudyStudioSnapshot local, bool hadLocalCache = true)
    {
        _remoteSyncedKey = key;
        if (api is null) return local;
        try
        {
            var res = await api.GetAsync();
            if (!res.Ok || res.Value is null) return local;

            if (!res.Value.Initialized)
            {
                // Premier démarrage côté serveur : on pousse l'état local (ou par défaut) pour initialiser le compte
                var pushed = await api.SyncAsync(local, baseRevision: 0);
                if (pushed.Ok && pushed.Value is not null)
                    _serverRevision = pushed.Value.Revision;
                return local;
            }

            _serverRevision = res.Value.Revision;
            var reconciled = hadLocalCache
                ? local.MergeWithRemote(res.Value.State, isWindows: false)
                : local.AdoptRemote(res.Value.State, isWindows: false);

            if (hadLocalCache && local.HasNewerLocalContent(res.Value.State))
            {
                var pushed = await api.SyncAsync(reconciled, res.Value.Revision);
                if (pushed.Ok && pushed.Value is not null)
                {
                    _serverRevision = pushed.Value.Revision;
                    reconciled = reconciled.MergeWithRemote(pushed.Value.State, isWindows: false);
                }
            }

            _cached = reconciled;
            _cachedKey = key;
            await WriteLocalCacheAsync(key, reconciled);
            return reconciled;
        }
        catch
        {
            return local;
        }
    }

    public async Task SaveAsync(StudyStudioSnapshot snapshot, Guid? userId = null)
    {
        var key = KeyFor(userId);
        var normalized = snapshot with { Preferences = snapshot.Preferences.Normalized(isWindows: false) };
        _cached = normalized;
        _cachedKey = key;

        await WriteLocalCacheAsync(key, normalized);
        Changed?.Invoke();

        if (api is not null && session?.IsAuthenticated == true)
        {
            try
            {
                var synced = await api.SyncAsync(normalized, _serverRevision);
                if (synced.Ok && synced.Value is not null)
                {
                    _serverRevision = synced.Value.Revision;
                    var reconciled = normalized.MergeWithRemote(synced.Value.State, isWindows: false);
                    _cached = reconciled;
                    await WriteLocalCacheAsync(key, reconciled);
                }
            }
            catch { /* mode hors ligne : la copie locale reste intacte */ }
        }
    }

    public async Task<UiPreferences> GetPreferencesAsync(Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        return snap.Preferences;
    }

    public async Task SavePreferencesAsync(UiPreferences preferences, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var clean = preferences.Normalized(isWindows: false);
        await SaveAsync(snap with { Preferences = clean }, userId);
        var mod = await ModuleAsync();
        if (mod is not null)
        {
            try
            {
                await mod.InvokeVoidAsync("applyUiPreferences", clean.Theme, clean.Font, clean.Density, clean.ReadingScale);
            }
            catch (JSDisconnectedException) { }
            catch (JSException) { }
        }
    }

    public async Task<StudyNote> UpsertNoteAsync(StudyNote note, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var notebookId = string.IsNullOrWhiteSpace(note.NotebookId)
            ? snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d"
            : note.NotebookId;

        var clean = note with
        {
            Id = string.IsNullOrWhiteSpace(note.Id) ? $"note-{Guid.NewGuid():N}"[..13] : note.Id,
            NotebookId = notebookId,
            Title = string.IsNullOrWhiteSpace(note.Title) ? "Note sans titre" : note.Title.Trim(),
            Content = note.Content?.Trim() ?? "",
            Status = string.IsNullOrWhiteSpace(note.Status) ? "Enregistrée" : note.Status,
            UpdatedAt = DateTime.UtcNow
        };

        var notes = snap.Notes.Where(n => !string.Equals(n.Id, clean.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        notes.Insert(0, clean);

        var notebooks = snap.Notebooks
            .Select(nb => string.Equals(nb.Id, notebookId, StringComparison.OrdinalIgnoreCase) ? nb with { UpdatedAt = DateTime.UtcNow } : nb)
            .ToList();

        await SaveAsync(snap with { Notes = notes, Notebooks = notebooks }, userId);
        return clean;
    }

    public async Task DeleteNoteAsync(string noteId, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var notes = snap.Notes.Where(n => !string.Equals(n.Id, noteId, StringComparison.OrdinalIgnoreCase)).ToList();
        await SaveAsync(snap with { Notes = notes }, userId);
    }

    public async Task<StudyNotebook> CreateNotebookAsync(string title, string? description = null, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var clean = new StudyNotebook(
            $"nb-{Guid.NewGuid():N}"[..11],
            string.IsNullOrWhiteSpace(title) ? "Nouveau carnet" : title.Trim(),
            string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            DateTime.UtcNow);
        var list = snap.Notebooks.ToList();
        list.Insert(0, clean);
        await SaveAsync(snap with { Notebooks = list }, userId);
        return clean;
    }

    public async Task<StudyProject> UpsertProjectAsync(StudyProject project, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var clean = project with
        {
            Id = string.IsNullOrWhiteSpace(project.Id) ? $"proj-{Guid.NewGuid():N}"[..13] : project.Id,
            Title = string.IsNullOrWhiteSpace(project.Title) ? "Nouveau projet" : project.Title.Trim(),
            UpdatedAt = DateTime.UtcNow
        };

        var list = snap.Projects.Where(p => !string.Equals(p.Id, clean.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Insert(0, clean);
        await SaveAsync(snap with { Projects = list }, userId);
        return clean;
    }

    public async Task DeleteProjectAsync(string projectId, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var list = snap.Projects.Where(p => !string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase)).ToList();
        await SaveAsync(snap with { Projects = list }, userId);
    }

    public async Task<StudyAgentSession> RecordSessionAsync(StudyAgentSession session, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var clean = session with
        {
            Id = string.IsNullOrWhiteSpace(session.Id) ? $"sess-{Guid.NewGuid():N}"[..13] : session.Id,
            UpdatedAt = DateTime.UtcNow
        };
        var list = snap.Sessions.Where(s => !string.Equals(s.Id, clean.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Insert(0, clean);
        if (list.Count > 30) list = list.Take(30).ToList();
        await SaveAsync(snap with { Sessions = list }, userId);
        return clean;
    }

    public async Task<StudyLibraryItem> AddLibraryItemAsync(StudyLibraryItem item, Guid? userId = null)
    {
        var snap = await LoadAsync(userId);
        var clean = item with
        {
            Id = string.IsNullOrWhiteSpace(item.Id) ? $"lib-{Guid.NewGuid():N}"[..12] : item.Id,
            UpdatedAt = DateTime.UtcNow
        };
        var list = snap.LibraryItems.Where(i => !string.Equals(i.Id, clean.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Insert(0, clean);
        await SaveAsync(snap with { LibraryItems = list }, userId);
        return clean;
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try { await _module.DisposeAsync(); } catch (JSDisconnectedException) { }
        }
    }
}
