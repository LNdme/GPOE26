using GPOE26.Desktop.Controls;
using GPOE26.Desktop.Services;
using GPOE26.UI.Models;
using GPOE26.UI.Services.Offline;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GPOE26.Desktop;

/// <summary>
/// Espace d'étude complet de l'application Windows (Accueil, Notes, Projets, Atelier projet,
/// Sessions, Paramètres, panneau droit Agent|Notes et palette rapide Ctrl+K), stocké localement
/// dans SQLite (<see cref="LocalStore"/>) par utilisateur.
/// </summary>
public sealed partial class MainWindow
{
    private const string StudioKey = "studio:v1";

    private StudyStudioSnapshot? _studio;
    private string? _studioNotebookId;
    private string? _studioNoteId;
    private string _studioNoteQuery = "";
    private string? _studioProjectId;
    private string _studioProjectQuery = "";
    private string _studioProjectStatus = "Tous";
    private bool _studioProjectCreating;
    private string _studioProjectTab = "Plan";
    private string? _studioSessionId;
    private string _rightTab = "agent";   // "agent" | "notes"
    private string _uiFont = "geist";
    private string _uiDensity = "compact";

    private async Task<StudyStudioSnapshot> LoadStudioAsync()
    {
        if (_studio is not null) return _studio;
        if (_app.UserId is { } uid && await _store.GetAsync<StudyStudioSnapshot>(uid, StudioKey) is { } stored)
        {
            _studio = stored.Value with { Preferences = stored.Value.Preferences.Normalized(isWindows: true) };
            return _studio;
        }
        _studio = StudyStudioSnapshot.CreateDefault(isWindows: true);
        return _studio;
    }

    private async Task SaveStudioAsync(StudyStudioSnapshot updated)
    {
        _studio = updated with { Preferences = updated.Preferences.Normalized(isWindows: true) };
        if (_app.UserId is { } uid)
            await _store.PutAsync(uid, StudioKey, _studio);
    }

    // ══════════════════════════ Navigation & Pages Studio ══════════════════════════

    private async Task ShowHomeAsync()
    {
        var snap = await LoadStudioAsync();
        var offlineCount = _app.UserId is { } uid ? (await _offline.Library.GetSummaryAsync(uid)).TotalItems : 0;
        await ToolView.ShowToolAsync(DesktopStudyPages.Home(snap, _courses.Count, offlineCount));
    }

    private async Task ShowNotesAsync(string? toast = null)
    {
        var snap = await LoadStudioAsync();
        _studioNoteId ??= snap.Notes.FirstOrDefault()?.Id;
        await ToolView.ShowToolAsync(DesktopStudyPages.Notes(snap, _studioNotebookId, _studioNoteId, _studioNoteQuery, toast));
    }

    private async Task ShowProjectsAsync()
    {
        var snap = await LoadStudioAsync();
        _studioProjectId ??= snap.Projects.FirstOrDefault()?.Id;
        await ToolView.ShowToolAsync(DesktopStudyPages.Projects(snap, _studioProjectId, _studioProjectQuery, _studioProjectStatus, _studioProjectCreating));
    }

    private async Task ShowProjectWorkshopAsync(string projectId, string? tab = null)
    {
        var snap = await LoadStudioAsync();
        if (tab is not null) _studioProjectTab = tab;
        var project = snap.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase))
            ?? snap.Projects.FirstOrDefault();
        if (project is null) { await ShowProjectsAsync(); return; }
        _studioProjectId = project.Id;
        StageTitle.Text = project.Title;
        StageSubtitle.Text = $"  ·  {project.Kind}";
        await ToolView.ShowToolAsync(DesktopStudyPages.ProjectWorkshop(snap, project, _studioProjectTab));
    }

    private async Task ShowSessionsAsync()
    {
        var snap = await LoadStudioAsync();
        _studioSessionId ??= snap.Sessions.FirstOrDefault()?.Id;
        await ToolView.ShowToolAsync(DesktopStudyPages.Sessions(snap, _studioSessionId));
    }

    private async Task ShowSettingsAsync(string? toast = null)
    {
        var snap = await LoadStudioAsync();
        var theme = await _store.GetSettingAsync(ThemeKey) ?? "dark";
        var step = Typography.Step(_textSize);
        var prefs = snap.Preferences with
        {
            Theme = theme,
            Font = _uiFont,
            Density = _uiDensity,
            ReadingScale = Typography.ScaleFromStep(step)
        };
        await ToolView.ShowToolAsync(DesktopStudyPages.Settings(prefs, snap.Notes.Count, snap.Projects.Count, toast));
    }

    // ══════════════════════════ Panneau droit : Agent | Notes ══════════════════════════

    private async void OnRightTabAgent(object sender, RoutedEventArgs e) => await SwitchRightTabAsync("agent");
    private async void OnRightTabNotes(object sender, RoutedEventArgs e) => await SwitchRightTabAsync("notes");

    private async Task SwitchRightTabAsync(string tab)
    {
        _rightTab = tab == "notes" ? "notes" : "agent";
        UpdateRightTabChrome();
        if (_rightTab == "notes")
        {
            var snap = await LoadStudioAsync();
            var docTitle = _openArticleTitle ?? _current?.Title ?? "Notes d'étude";
            var docRef = _openArticleId is not null ? $"arXiv:{_openArticleId}" : _current?.Title;
            await ChatView.ShowToolAsync(DesktopStudyPages.SideNotes(snap, docTitle, docRef));
        }
        else
        {
            if (_openArticleId is not null)
                await RenderPaperChatAsync();
            else if (_conversation is not null)
                await RenderConversationAsync();
            else
                await ShowChatPlaceholderAsync();
        }
    }

    private bool IsDarkActive => Root.RequestedTheme switch
    {
        ElementTheme.Dark => true,
        ElementTheme.Light => false,
        _ => Root.ActualTheme == ElementTheme.Dark
    };

    /// <summary>Résout un pinceau défini dans ThemeDictionaries (Dark / Light) sans KeyNotFoundException en WinUI 3.</summary>
    private Brush ThemeBrush(string key)
    {
        var themeKey = IsDarkActive ? "Dark" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var dictObj)
            && dictObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out var themed)
            && themed is Brush themedBrush)
            return themedBrush;
        if (Application.Current.Resources.TryGetValue(key, out var fallback) && fallback is Brush brush)
            return brush;
        return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void UpdateRightTabChrome()
    {
        var activeBg = ThemeBrush("AppActiveRowBrush");
        AgentTabButton.Background = _rightTab == "agent" ? activeBg : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        NotesTabButton.Background = _rightTab == "notes" ? activeBg : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Composer.Visibility = _rightTab == "agent" ? Visibility.Visible : Visibility.Collapsed;
    }

    // ══════════════════════════ Police & Densité en direct ══════════════════════════

    private async Task ApplyUiFontAndDensityAsync(string? font, string? density, bool refresh)
    {
        _uiFont = Typography.NormalizeFont(font);
        _uiDensity = Typography.NormalizeDensity(density);
        var step = Typography.Step(_textSize);
        Shell.FontFamily = new FontFamily(Typography.FontStack(_uiFont));
        Shell.FontSize = Typography.Body(step, _uiDensity);
        if (refresh)
        {
            Typography.Apply(Application.Current.Resources, step, _uiFont, _uiDensity);
            var requested = Root.RequestedTheme;
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            Root.RequestedTheme = requested;
        }
        await Task.WhenAll(
            CourseReader.SetFontAsync(_uiFont), ChatView.SetFontAsync(_uiFont), ToolView.SetFontAsync(_uiFont),
            CourseReader.SetDensityAsync(_uiDensity), ChatView.SetDensityAsync(_uiDensity), ToolView.SetDensityAsync(_uiDensity));
    }

    // ══════════════════════════ Palette rapide Ctrl+K ══════════════════════════

    private async void OnCommandPaletteClick(object sender, RoutedEventArgs e) => await ShowCommandPaletteAsync();

    private async Task ShowCommandPaletteAsync()
    {
        if (!_app.IsSignedIn || Root.XamlRoot is null) return;
        var panel = new StackPanel { Spacing = 6, Width = 380 };
        var box = new TextBox { PlaceholderText = "Rechercher une vue ou une action…" };
        var results = new StackPanel { Spacing = 2 };

        void Rebuild(string filter)
        {
            results.Children.Clear();
            var items = new (string Id, string Label)[]
            {
                ("home", "Accueil · Reprendre l'étude"),
                ("discover", "Explorer · Articles scientifiques arXiv"),
                ("offline", "Bibliothèque · Documents et hors connexion"),
                ("notes", "Notes d'étude · Carnets et synthèses"),
                ("projects", "Projets · Prototypes, articles, sites web"),
                ("sessions", "Sessions · Discussions avec l'agent"),
                ("settings", "Paramètres · Thème OpenCode / Clair QM & police"),
                ("theme-toggle", "Basculer OpenCode Sombre ↔ Clair QM")
            };
            foreach (var (id, label) in items.Where(i => string.IsNullOrWhiteSpace(filter) || i.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                var btn = new Button
                {
                    Content = label,
                    Tag = id,
                    Style = (Style)Application.Current.Resources["MenuRowButton"]
                };
                results.Children.Add(btn);
            }
        }

        string? chosen = null;
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Navigation rapide (Ctrl+K)",
            CloseButtonText = "Fermer",
            Content = panel
        };

        void WireButtons()
        {
            foreach (var btn in results.Children.OfType<Button>())
                btn.Click += (_, _) => { chosen = (string)btn.Tag; dialog.Hide(); };
        }

        Rebuild("");
        WireButtons();
        box.TextChanged += (_, _) => { Rebuild(box.Text.Trim()); WireButtons(); };
        panel.Children.Add(box);
        panel.Children.Add(results);

        await dialog.ShowAsync();
        if (chosen is null) return;
        if (chosen == "theme-toggle")
        {
            var next = Root.ActualTheme == ElementTheme.Dark ? "light" : "dark";
            await _store.SetSettingAsync(ThemeKey, next);
            await ApplyThemeAsync(next);
            if (_tool == "settings") await ShowSettingsAsync();
            return;
        }
        await ShowToolAsync(chosen);
    }

    // ══════════════════════════ Actions des vues DesktopStudyPages ══════════════════════════

    private async Task<bool> TryHandleStudioActionAsync(ToolAction action)
    {
        var snap = await LoadStudioAsync();
        switch (action.Name)
        {
            case "studio-nav" when action.Value is { Length: > 0 } target:
                await ShowToolAsync(target);
                return true;

            case "studio-new-session":
                await SwitchRightTabAsync("agent");
                await OpenTutorAsync(null);
                return true;

            case "note-select" when action.Value is { Length: > 0 } noteId:
                _studioNoteId = noteId;
                if (_tool != "notes") await ShowToolAsync("notes"); else await ShowNotesAsync();
                return true;

            case "note-search":
                _studioNoteQuery = action.Values.GetValueOrDefault("q", "").Trim();
                _studioNotebookId = action.Values.GetValueOrDefault("notebookId", "");
                await ShowNotesAsync();
                return true;

            case "note-new":
            {
                var nbId = !string.IsNullOrWhiteSpace(_studioNotebookId)
                    ? _studioNotebookId
                    : snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d";
                var created = new StudyNote($"note-{Guid.NewGuid():N}"[..13], nbId, "Nouvelle note d'étude", "", "Enregistrée", null, null, null, null, false, DateTime.UtcNow);
                var notes = snap.Notes.ToList();
                notes.Insert(0, created);
                await SaveStudioAsync(snap with { Notes = notes });
                _studioNoteId = created.Id;
                await ShowNotesAsync("Nouvelle note créée.");
                return true;
            }

            case "note-save":
            {
                var noteId = action.Values.GetValueOrDefault("noteId", _studioNoteId ?? "");
                var existing = snap.Notes.FirstOrDefault(n => n.Id == noteId);
                if (existing is null) return true;
                var updated = existing with
                {
                    Title = string.IsNullOrWhiteSpace(action.Values.GetValueOrDefault("title")) ? "Note sans titre" : action.Values["title"].Trim(),
                    Content = action.Values.GetValueOrDefault("content", "").Trim(),
                    Status = action.Values.GetValueOrDefault("status", existing.Status),
                    SourceRef = string.IsNullOrWhiteSpace(action.Values.GetValueOrDefault("sourceRef")) ? null : action.Values["sourceRef"].Trim(),
                    LinkedProjectId = string.IsNullOrWhiteSpace(action.Values.GetValueOrDefault("projectId")) ? null : action.Values["projectId"].Trim(),
                    UpdatedAt = DateTime.UtcNow
                };
                var notes = snap.Notes.Select(n => n.Id == updated.Id ? updated : n).ToList();
                await SaveStudioAsync(snap with { Notes = notes });
                await ShowNotesAsync("Note enregistrée localement.");
                return true;
            }

            case "note-delete" when action.Value is { Length: > 0 } delId:
            {
                var notes = snap.Notes.Where(n => n.Id != delId).ToList();
                await SaveStudioAsync(snap with { Notes = notes });
                _studioNoteId = notes.FirstOrDefault()?.Id;
                await ShowNotesAsync("Note supprimée.");
                return true;
            }

            case "note-export":
            {
                var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                var path = Path.Combine(string.IsNullOrWhiteSpace(docs) ? _store.Folder : docs, $"gpoe26-notes-{DateTime.Now:yyyyMMdd-HHmm}.md");
                await File.WriteAllTextAsync(path, snap.ExportNotesMarkdown());
                if (_tool == "settings") await ShowSettingsAsync($"Export enregistré : {path}");
                else await ShowNotesAsync($"Export enregistré : {path}");
                return true;
            }

            case "side-note-add":
            {
                var title = action.Values.GetValueOrDefault("title", "").Trim();
                var body = action.Values.GetValueOrDefault("content", "").Trim();
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return true;
                var note = new StudyNote(
                    $"note-{Guid.NewGuid():N}"[..13],
                    snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d",
                    string.IsNullOrWhiteSpace(title) ? "Note rapide" : title,
                    body,
                    "Enregistrée",
                    _openArticleTitle ?? _current?.Title,
                    action.Values.GetValueOrDefault("sourceRef"),
                    null,
                    snap.Projects.FirstOrDefault()?.Id,
                    false,
                    DateTime.UtcNow);
                var notes = snap.Notes.ToList();
                notes.Insert(0, note);
                await SaveStudioAsync(snap with { Notes = notes });
                await SwitchRightTabAsync("notes");
                return true;
            }

            case "side-note-ask-agent":
                await SwitchRightTabAsync("agent");
                await OpenTutorAsync("Rédige une note d'étude synthétique (titre, 4 points clés et 1 test pratique) sur ce que je lis.");
                return true;

            case "article-add-note" when action.Value is { Length: > 0 } artPaperId:
            {
                var entry = _app.UserId is { } uid ? await _offline.Library.GetArticleAsync(uid, artPaperId) : null;
                var paper = entry?.Paper ?? FindKnownPaper(artPaperId);
                var noteTitle = paper?.Title ?? _openArticleTitle ?? $"Article arXiv:{artPaperId}";
                var snippet = !string.IsNullOrWhiteSpace(entry?.Overview?.Markdown)
                    ? entry.Overview.Markdown.Trim()
                    : paper?.Abstract?.Trim() ?? "";
                if (snippet.Length > 1400) snippet = snippet[..1400] + "…";
                var note = new StudyNote(
                    $"note-{Guid.NewGuid():N}"[..13],
                    snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d",
                    noteTitle,
                    snippet,
                    "Enregistrée",
                    noteTitle,
                    $"arXiv:{artPaperId}",
                    null,
                    snap.Projects.FirstOrDefault()?.Id,
                    false,
                    DateTime.UtcNow);
                var notes = snap.Notes.ToList();
                notes.Insert(0, note);
                await SaveStudioAsync(snap with { Notes = notes });
                _studioNoteId = note.Id;
                if (!_layout.AgentOpen) SetAgentOpen(true);
                await SwitchRightTabAsync("notes");
                return true;
            }

            case "chat-save-note" when action.Value is { Length: > 0 } replyText:
            {
                var body = replyText.Trim();
                if (string.IsNullOrWhiteSpace(body)) return true;
                var firstLine = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim().TrimStart('#', '-', '*', ' ') ?? "Synthèse de l'agent";
                if (firstLine.Length > 72) firstLine = firstLine[..71] + "…";
                var srcTitle = _openArticleTitle ?? _current?.Title;
                var srcRef = _openArticleId is not null ? $"arXiv:{_openArticleId}" : _current?.Title;
                var note = new StudyNote(
                    $"note-{Guid.NewGuid():N}"[..13],
                    snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d",
                    firstLine,
                    body,
                    "Synthèse",
                    srcTitle,
                    srcRef,
                    null,
                    snap.Projects.FirstOrDefault()?.Id,
                    true,
                    DateTime.UtcNow);
                var notes = snap.Notes.ToList();
                notes.Insert(0, note);
                await SaveStudioAsync(snap with { Notes = notes });
                _studioNoteId = note.Id;
                if (_tool == "notes") await ShowNotesAsync("Réponse de l'agent ajoutée à vos notes.");
                return true;
            }

            case "project-toggle-new":
                _studioProjectCreating = !_studioProjectCreating;
                await ShowProjectsAsync();
                return true;

            case "project-search":
                _studioProjectQuery = action.Values.GetValueOrDefault("q", "").Trim();
                await ShowProjectsAsync();
                return true;

            case "project-filter" when action.Value is { Length: > 0 } st:
                _studioProjectStatus = st;
                await ShowProjectsAsync();
                return true;

            case "project-select" when action.Value is { Length: > 0 } pid:
                _studioProjectId = pid;
                await ShowProjectsAsync();
                return true;

            case "project-create":
            {
                var title = action.Values.GetValueOrDefault("title", "").Trim();
                if (string.IsNullOrWhiteSpace(title)) return true;
                var kind = action.Values.GetValueOrDefault("kind", "Prototype");
                var domain = action.Values.GetValueOrDefault("domain", kind).Trim();
                var goal = action.Values.GetValueOrDefault("goal", "Construire et documenter le livrable étape par étape.").Trim();
                var proj = new StudyProject(
                    $"proj-{Guid.NewGuid():N}"[..13],
                    title,
                    string.IsNullOrWhiteSpace(domain) ? kind : domain,
                    kind,
                    goal,
                    "En cours",
                    "Cadrage et premier essai",
                    [
                        new("s-1", 1, "Cadrer les objectifs et sources", "Rassembler les articles et notes nécessaires.", "En cours", []),
                        new("s-2", 2, "Construire le premier prototype / brouillon", "Réaliser une première version vérifiable.", "À faire", []),
                        new("s-3", 3, "Documenter les résultats et limites", "Consolider schémas, protocole et livrables.", "À faire", [])
                    ],
                    [], [], [], DateTime.UtcNow);
                var list = snap.Projects.ToList();
                list.Insert(0, proj);
                await SaveStudioAsync(snap with { Projects = list });
                _studioProjectCreating = false;
                _studioProjectId = proj.Id;
                _tool = "project-workshop";
                await ShowProjectWorkshopAsync(proj.Id, "Plan");
                return true;
            }

            case "project-open" when action.Value is { Length: > 0 } openPid:
                _studioProjectId = openPid;
                _tool = "project-workshop";
                ApplyStage();
                MarkTool();
                await ShowProjectWorkshopAsync(openPid, "Plan");
                return true;

            case "project-tab" when action.Value is { Length: > 0 } payload:
            {
                var sep = payload.IndexOf('|');
                if (sep > 0) await ShowProjectWorkshopAsync(payload[..sep], payload[(sep + 1)..]);
                return true;
            }

            case "project-ask-agent" when action.Value is { Length: > 0 } askPid:
            {
                var proj = snap.Projects.FirstOrDefault(p => p.Id == askPid);
                await SwitchRightTabAsync("agent");
                await OpenTutorAsync(proj is null
                    ? "Aide-moi à planifier mon projet."
                    : $"Pour mon projet « {proj.Title} » ({proj.Kind}), transforme l'étape « {proj.NextStep?.Title ?? proj.CurrentMilestone} » en une checklist concrète et vérifiable.");
                return true;
            }

            case "step-cycle" when action.Value is { Length: > 0 } stepPayload:
            {
                var parts = stepPayload.Split('|');
                if (parts.Length == 2 && snap.Projects.FirstOrDefault(p => p.Id == parts[0]) is { } proj)
                {
                    var steps = proj.Steps.Select(s => s.Id == parts[1]
                        ? s with { Status = s.Status switch { "À faire" => "En cours", "En cours" => "Terminé", _ => "À faire" } }
                        : s).ToList();
                    var updated = proj with { Steps = steps, UpdatedAt = DateTime.UtcNow };
                    await SaveStudioAsync(snap with { Projects = snap.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList() });
                    await ShowProjectWorkshopAsync(updated.Id, "Plan");
                }
                return true;
            }

            case "check-toggle" when action.Value is { Length: > 0 } checkPayload:
            {
                var parts = checkPayload.Split('|');
                if (parts.Length == 3 && snap.Projects.FirstOrDefault(p => p.Id == parts[0]) is { } proj)
                {
                    var steps = proj.Steps.Select(s => s.Id == parts[1]
                        ? s with { Checklist = s.Checklist.Select(c => c.Id == parts[2] ? c with { Done = !c.Done } : c).ToList() }
                        : s).ToList();
                    var updated = proj with { Steps = steps, UpdatedAt = DateTime.UtcNow };
                    await SaveStudioAsync(snap with { Projects = snap.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList() });
                    await ShowProjectWorkshopAsync(updated.Id, "Plan");
                }
                return true;
            }

            case "step-add":
            {
                var pid = action.Values.GetValueOrDefault("projectId", _studioProjectId ?? "");
                var stTitle = action.Values.GetValueOrDefault("stepTitle", "").Trim();
                if (string.IsNullOrWhiteSpace(stTitle) || snap.Projects.FirstOrDefault(p => p.Id == pid) is not { } proj) return true;
                var steps = proj.Steps.ToList();
                var nextOrder = steps.Count == 0 ? 1 : steps.Max(s => s.Order) + 1;
                steps.Add(new ProjectStep($"step-{Guid.NewGuid():N}"[..10], nextOrder, stTitle, action.Values.GetValueOrDefault("stepDesc", "").Trim(), "À faire", []));
                var updated = proj with { Steps = steps, UpdatedAt = DateTime.UtcNow };
                await SaveStudioAsync(snap with { Projects = snap.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList() });
                await ShowProjectWorkshopAsync(updated.Id, "Plan");
                return true;
            }

            case "journal-add":
            {
                var pid = action.Values.GetValueOrDefault("projectId", _studioProjectId ?? "");
                var jTitle = action.Values.GetValueOrDefault("title", "").Trim();
                var jBody = action.Values.GetValueOrDefault("content", "").Trim();
                if (string.IsNullOrWhiteSpace(jTitle) || string.IsNullOrWhiteSpace(jBody) || snap.Projects.FirstOrDefault(p => p.Id == pid) is not { } proj) return true;
                var list = proj.Journal.ToList();
                list.Insert(0, new ProjectJournalEntry($"jrn-{Guid.NewGuid():N}"[..10], jTitle, jBody, "Vous", DateTime.UtcNow));
                var updated = proj with { Journal = list, UpdatedAt = DateTime.UtcNow };
                await SaveStudioAsync(snap with { Projects = snap.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList() });
                await ShowProjectWorkshopAsync(updated.Id, "Journal");
                return true;
            }

            case "session-select" when action.Value is { Length: > 0 } sid:
                _studioSessionId = sid;
                if (_tool != "sessions") await ShowToolAsync("sessions"); else await ShowSessionsAsync();
                return true;

            case "session-save-note" when action.Value is { Length: > 0 } saveSid:
            {
                var sess = snap.Sessions.FirstOrDefault(s => s.Id == saveSid);
                if (sess is null) return true;
                var note = new StudyNote(
                    $"note-{Guid.NewGuid():N}"[..13],
                    snap.Notebooks.FirstOrDefault()?.Id ?? "nb-vision-3d",
                    sess.Title,
                    sess.LastReply,
                    "Synthèse",
                    sess.ContextLabel,
                    sess.SourceRef ?? sess.ContextLabel,
                    null,
                    snap.Projects.FirstOrDefault()?.Id,
                    true,
                    DateTime.UtcNow);
                var notes = snap.Notes.ToList();
                notes.Insert(0, note);
                await SaveStudioAsync(snap with { Notes = notes });
                _studioNoteId = note.Id;
                await ShowToolAsync("notes");
                return true;
            }

            case "pref-theme" when action.Value is { Length: > 0 } th:
                await _store.SetSettingAsync(ThemeKey, th);
                await ApplyThemeAsync(th);
                await ShowSettingsAsync(th == "dark" ? "Thème OpenCode Sombre activé." : th == "light" ? "Thème Clair QM activé." : "Thème Windows activé.");
                return true;

            case "pref-font" when action.Value is { Length: > 0 } font:
                await _store.SetSettingAsync(Typography.FontSettingKey, font);
                await ApplyUiFontAndDensityAsync(font, _uiDensity, refresh: true);
                await ShowSettingsAsync("Police de l'interface mise à jour.");
                return true;

            case "pref-density" when action.Value is { Length: > 0 } density:
                await _store.SetSettingAsync(Typography.DensitySettingKey, density);
                await ApplyUiFontAndDensityAsync(_uiFont, density, refresh: true);
                await ShowSettingsAsync("Densité mise à jour.");
                return true;

            case "pref-scale" when int.TryParse(action.Value, out var scale):
            {
                var sizeKey = Typography.StepFromScale(scale) switch { 2 => "grand", 1 => "plus", _ => "normal" };
                await _store.SetSettingAsync(Typography.SettingKey, sizeKey);
                await ApplyTextSizeAsync(sizeKey, refresh: true);
                await ShowSettingsAsync($"Taille de texte réglée sur {scale} %.");
                return true;
            }

            case "pref-proposals" when action.Value is { Length: > 0 } propMode:
                await SaveStudioAsync(snap with { Preferences = snap.Preferences with { AgentNoteProposals = propMode } });
                await ShowSettingsAsync("Préférence des propositions de notes enregistrée.");
                return true;

            default:
                return false;
        }
    }
}
