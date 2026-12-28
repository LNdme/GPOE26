using System.Text;

namespace GPOE26.UI.Models;

/// <summary>
/// Préférences visuelles et de confort d'étude partagées entre Web et Windows :
/// thème, police au choix de l'utilisateur, densité des boutons, confort de lecture et comportement des notes de l'agent.
/// </summary>
public sealed record UiPreferences(
    string Theme = "light",
    string Font = "default",
    string Density = "compact",
    int ReadingScale = 100,
    string PdfTypography = "original",
    string AgentNoteProposals = "ask")
{
    public static readonly UiPreferences WebDefault = new(
        Theme: "light",
        Font: "default",
        Density: "compact",
        ReadingScale: 100,
        PdfTypography: "original",
        AgentNoteProposals: "ask");

    public static readonly UiPreferences WindowsDefault = new(
        Theme: "dark",
        Font: "geist",
        Density: "compact",
        ReadingScale: 100,
        PdfTypography: "original",
        AgentNoteProposals: "ask");

    public UiPreferences Normalized(bool isWindows = false)
    {
        var fallback = isWindows ? WindowsDefault : WebDefault;
        var theme = Theme is "light" or "dark" or "system" ? Theme : fallback.Theme;
        var font = Font is "default" or "geist" or "inter" or "mono" or "system" ? Font : fallback.Font;
        var density = Density is "compact" or "comfortable" ? Density : fallback.Density;
        var scale = Math.Clamp(ReadingScale, 85, 130);
        var pdf = PdfTypography is "original" or "adapted" ? PdfTypography : "original";
        var proposals = AgentNoteProposals is "ask" or "auto" or "off" ? AgentNoteProposals : "ask";
        return new UiPreferences(theme, font, density, scale, pdf, proposals);
    }
}

/// <summary>Carnet thématique regroupant les notes d'étude liées aux lectures et projets.</summary>
public sealed record StudyNotebook(
    string Id,
    string Title,
    string? Description,
    DateTime UpdatedAt);

/// <summary>Note d'étude rédigée par l'apprenant ou proposée par l'agent, ancrée sur une source et reliable à un projet.</summary>
public sealed record StudyNote(
    string Id,
    string NotebookId,
    string Title,
    string Content,
    string Status,
    string? SourceTitle,
    string? SourceRef,
    string? SourceHref,
    string? LinkedProjectId,
    bool CreatedByAgent,
    DateTime UpdatedAt);

/// <summary>Élément de checklist d'une étape d'atelier projet.</summary>
public sealed record ProjectChecklistItem(
    string Id,
    string Label,
    bool Done);

/// <summary>Étape du plan de travail d'un projet complexe (prototype, article scientifique, site web, circuit).</summary>
public sealed record ProjectStep(
    string Id,
    int Order,
    string Title,
    string Description,
    string Status,
    List<ProjectChecklistItem> Checklist,
    string? LinkedNoteId = null);

/// <summary>Source liée à un projet (article arXiv, livre, cours, PDF importé ou note d'étude).</summary>
public sealed record ProjectSource(
    string Id,
    string Title,
    string Kind,
    string? Reference,
    string? Href);

/// <summary>Entrée datée du journal d'essais / de recherche d'un projet.</summary>
public sealed record ProjectJournalEntry(
    string Id,
    string Title,
    string Content,
    string Author,
    DateTime CreatedAt);

/// <summary>Livrable concret produit dans l'atelier projet (documentation, manuscrit, schéma, code).</summary>
public sealed record ProjectDeliverable(
    string Id,
    string Title,
    string Kind,
    string Status,
    string Content,
    DateTime UpdatedAt);

/// <summary>
/// Projet complexe construit à partir des lectures et notes :
/// prototype matériel / robot / circuit, article scientifique, site web ou documentation technique.
/// </summary>
public sealed record StudyProject(
    string Id,
    string Title,
    string Domain,
    string Kind,
    string Goal,
    string Status,
    string CurrentMilestone,
    List<ProjectStep> Steps,
    List<ProjectSource> Sources,
    List<ProjectJournalEntry> Journal,
    List<ProjectDeliverable> Deliverables,
    DateTime UpdatedAt)
{
    public int CompletedSteps => Steps.Count(s => string.Equals(s.Status, "Terminé", StringComparison.OrdinalIgnoreCase));
    public int TotalSteps => Steps.Count;
    public int ProgressPercent => TotalSteps == 0 ? 0 : (int)Math.Round(CompletedSteps * 100.0 / TotalSteps);
    public ProjectStep? NextStep =>
        Steps.OrderBy(s => s.Order).FirstOrDefault(s => string.Equals(s.Status, "En cours", StringComparison.OrdinalIgnoreCase))
        ?? Steps.OrderBy(s => s.Order).FirstOrDefault(s => !string.Equals(s.Status, "Terminé", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Proposition structurée produite par l'agent de projet (checklist ou nouvelle étape à valider).</summary>
public sealed record AgentPlanProposal(
    string Id,
    string TargetStepTitle,
    string Title,
    List<string> Items,
    string? SourceNoteTitle,
    bool Applied = false);

/// <summary>Session récente avec l'agent (ancrée sur un document ou un projet).</summary>
public sealed record StudyAgentSession(
    string Id,
    string Title,
    string ContextKind,
    string ContextLabel,
    string? ContextHref,
    string LastPrompt,
    string LastReply,
    string? SourceRef,
    DateTime UpdatedAt);

/// <summary>Document personnel ajouté à la bibliothèque d'étude (PDF, lien d'article, livre ou doc locale).</summary>
public sealed record StudyLibraryItem(
    string Id,
    string Title,
    string Kind,
    string Collection,
    string Status,
    string? Meta,
    string? Href,
    DateTime UpdatedAt);

/// <summary>État complet de l'atelier d'étude personnel (carnets, notes, projets, bibliothèque, sessions, préférences).</summary>
public sealed record StudyStudioSnapshot(
    UiPreferences Preferences,
    List<StudyNotebook> Notebooks,
    List<StudyNote> Notes,
    List<StudyProject> Projects,
    List<StudyAgentSession> Sessions,
    List<StudyLibraryItem> LibraryItems)
{
    public static StudyStudioSnapshot CreateDefault(bool isWindows = false)
    {
        var now = DateTime.UtcNow;
        var nbVision = new StudyNotebook(
            "nb-vision-3d",
            "Vision 3D",
            "Notes de lecture, hypothèses et protocoles de reconstruction géométrique.",
            now.AddHours(-2));
        var nbSystems = new StudyNotebook(
            "nb-electronique",
            "Systèmes & Prototypes",
            "Notes matérielles, capteurs, circuits et documentation technique.",
            now.AddDays(-1));

        var note1 = new StudyNote(
            "note-boucle",
            nbVision.Id,
            "Comprendre la boucle d'apprentissage",
            "Le solveur multi-vues propose une estimation initiale de profondeur et de pose. Les correspondances prédites par le modèle sont ensuite réinjectées dans le solveur pour affiner l'apprentissage, ce qui permet au réseau entraîné de dépasser son propre superviseur.",
            "Enregistrée",
            "SSUP3R : une vision géométrique 3D qui dépasse sa supervision",
            "SSUP3R · § Résumé",
            "/app/explorer",
            "proj-scanner-3d",
            CreatedByAgent: true,
            UpdatedAt: now.AddHours(-3));

        var note2 = new StudyNote(
            "note-prises-vue",
            nbVision.Id,
            "Comparer deux prises de vue",
            "Garder l'éclairage fixe et changer l'angle de capture (15° à 35°) autour d'un objet mat sur fond uni. Relever systématiquement les surfaces réfléchissantes ou mal reconstruites dans le journal d'essais.",
            "À tester",
            "SSUP3R : une vision géométrique 3D qui dépasse sa supervision",
            "SSUP3R · § Méthode",
            "/app/explorer",
            "proj-scanner-3d",
            CreatedByAgent: false,
            UpdatedAt: now.AddHours(-1));

        var note3 = new StudyNote(
            "note-calib-capteur",
            nbSystems.Id,
            "Protocole de calibration banc optique",
            "Avant chaque série de tests sur le prototype, vérifier la distance focale fixe, le niveau d'exposition et l'alignement de la base rotative pas-à-pas.",
            "Synthèse",
            "Journal des essais — Banc optique",
            "Doc locale · Protocole v1",
            null,
            "proj-scanner-3d",
            CreatedByAgent: false,
            UpdatedAt: now.AddDays(-1));

        var scannerProject = new StudyProject(
            Id: "proj-scanner-3d",
            Title: "Scanner 3D de bureau",
            Domain: "Vision 3D",
            Kind: "Prototype",
            Goal: "Construire un prototype reproductible capable de reconstruire un petit objet à partir de deux vues, puis documenter le protocole complet.",
            Status: "En cours",
            CurrentMilestone: "Premier essai reproductible",
            Steps:
            [
                new ProjectStep(
                    "step-1", 1, "Cadrer le test",
                    "Choisir l'objet de référence et définir les critères de comparaison géométrique.",
                    "Terminé",
                    [
                        new ProjectChecklistItem("chk-1", "Sélectionner un objet mat de 10 à 15 cm", true),
                        new ProjectChecklistItem("chk-2", "Définir la métrique d'erreur visuelle et de complétude", true)
                    ]),
                new ProjectStep(
                    "step-2", 2, "Capturer deux vues",
                    "Fixer l'éclairage et photographier le même objet sous deux angles mesurés.",
                    "En cours",
                    [
                        new ProjectChecklistItem("chk-3", "Choisir un objet et un fond fixe", false),
                        new ProjectChecklistItem("chk-4", "Prendre deux photos sous des angles différents (20° et 35°)", false),
                        new ProjectChecklistItem("chk-5", "Noter les conditions d'éclairage dans le journal", false)
                    ],
                    LinkedNoteId: note2.Id),
                new ProjectStep(
                    "step-3", 3, "Comparer les reconstructions",
                    "Relever les zones bien reconstruites, les trous de profondeur et les artefacts.",
                    "À faire",
                    [
                        new ProjectChecklistItem("chk-6", "Lancer le pipeline deux-vues sur le jeu de test", false),
                        new ProjectChecklistItem("chk-7", "Exporter le nuage de points et inspecter les occlusions", false)
                    ]),
                new ProjectStep(
                    "step-4", 4, "Documenter le résultat",
                    "Joindre les images, le protocole reproductible, la nomenclature et les limites observées.",
                    "À faire",
                    [
                        new ProjectChecklistItem("chk-8", "Rédiger la fiche protocole et la liste de composants", false)
                    ])
            ],
            Sources:
            [
                new ProjectSource("src-1", "SSUP3R : une vision géométrique 3D qui dépasse sa supervision", "Article", "arXiv · § Méthode", "/app/explorer"),
                new ProjectSource("src-2", "Comparer deux prises de vue", "Note", "Carnet Vision 3D", "/app/notes"),
                new ProjectSource("src-3", "Journal des essais — Banc optique", "PDF", "Document local", "/app/bibliotheque")
            ],
            Journal:
            [
                new ProjectJournalEntry(
                    "jrn-1",
                    "Mise en place du banc de capture",
                    "Fond gris mat installé, lampe LED à 45° fixée sur pied. Première paire d'images nette mais léger reflet sur l'arête supérieure : à comparer avec un diffuseur papier.",
                    "Vous",
                    now.AddHours(-4)),
                new ProjectJournalEntry(
                    "jrn-2",
                    "Suggestion d'analyse comparative",
                    "L'agent recommande de conserver exactement la même exposition manuelle entre les deux angles afin d'éviter une dérive sur l'estimation de profondeur relative.",
                    "Agent",
                    now.AddHours(-2))
            ],
            Deliverables:
            [
                new ProjectDeliverable(
                    "del-1",
                    "Protocole de capture deux-vues v1",
                    "Documentation",
                    "En cours",
                    "# Protocole de capture\n\n1. Positionner l'objet au centre du plateau gradué.\n2. Maintenir une lumière diffuse constante.\n3. Capturer la vue A (0°) puis la vue B (+25°).\n4. Consigner ISO, vitesse et distance dans le journal.",
                    now.AddHours(-2))
            ],
            UpdatedAt: now.AddHours(-1));

        var articleProject = new StudyProject(
            Id: "proj-article-3d",
            Title: "Article sur la reconstruction 3D sans calibration",
            Domain: "Recherche",
            Kind: "Article",
            Goal: "Rédiger une note de synthèse scientifique comparant les solveurs auto-supervisés deux-vues et leurs limites en faible éclairage.",
            Status: "Brouillon",
            CurrentMilestone: "Plan détaillé & état de l'art",
            Steps:
            [
                new ProjectStep("a-1", 1, "Synthétiser 4 articles clés", "Comparer SSUP3R, VGGT, No Pose No Problem et MoGe.", "En cours",
                [
                    new ProjectChecklistItem("ac-1", "Extraire les hypothèses et jeux de données de chaque papier", true),
                    new ProjectChecklistItem("ac-2", "Construire le tableau comparatif dans les notes", false)
                ]),
                new ProjectStep("a-2", 2, "Rédiger la section Méthode", "Formaliser les équations et schémas de pipeline.", "À faire", []),
                new ProjectStep("a-3", 3, "Vérifier les citations et figures", "Exporter le manuscrit Markdown/LaTeX relu par l'agent.", "À faire", [])
            ],
            Sources:
            [
                new ProjectSource("as-1", "SSUP3R : une vision géométrique 3D qui dépasse sa supervision", "Article", "arXiv · Résumé", "/app/explorer")
            ],
            Journal: [],
            Deliverables:
            [
                new ProjectDeliverable("ad-1", "Plan de l'article (Introduction & État de l'art)", "Manuscrit", "Brouillon", "## 1. Problématique\nComment reconstruire une géométrie 3D fiable sans calibration préalable…", now.AddDays(-1))
            ],
            UpdatedAt: now.AddDays(-1));

        var webProject = new StudyProject(
            Id: "proj-portfolio-web",
            Title: "Portfolio interactif de prototypes",
            Domain: "Web & Documentation",
            Kind: "Web",
            Goal: "Publier un site clair présentant chaque prototype, sa documentation technique, ses schémas et les notes de recherche associées.",
            Status: "Brouillon",
            CurrentMilestone: "Architecture des pages",
            Steps:
            [
                new ProjectStep("w-1", 1, "Structurer les fiches projets", "Définir les blocs Problème, Architecture, Résultats et Limites.", "À faire", []),
                new ProjectStep("w-2", 2, "Intégrer les démos et schémas", "Relier chaque fiche aux notes d'étude et au dépôt Git.", "À faire", [])
            ],
            Sources: [],
            Journal: [],
            Deliverables: [],
            UpdatedAt: now.AddDays(-2));

        var sessions = new List<StudyAgentSession>
        {
            new(
                "sess-ssup3r",
                "Comprendre SSUP3R",
                "Document",
                "Vision 3D",
                "/app/explorer",
                "Comment le modèle peut-il dépasser son propre superviseur ?",
                "Le solveur multi-vues fournit un point de départ. Les correspondances apprises sont ensuite réinjectées dans le solveur, ce qui affine l'estimation plutôt que de simplement reproduire la première prédiction.",
                "SSUP3R · § Résumé",
                now.AddMinutes(-35)),
            new(
                "sess-essai",
                "Préparer le premier essai",
                "Projet",
                "Scanner 3D de bureau",
                "/app/projets/proj-scanner-3d",
                "Transforme ma note sur les prises de vue en une checklist de test reproductible.",
                "Checklist générée (3 points) reliée à l'étape 02 « Capturer deux vues » et à votre note « Comparer deux prises de vue ».",
                "Note · deux prises de vue",
                now.AddHours(-2))
        };

        var library = new List<StudyLibraryItem>
        {
            new("lib-1", "SSUP3R : une vision géométrique 3D qui dépasse sa supervision", "PDF", "Vision 3D", "En cours", "Article · Méthode, section 2 sur 3", "/app/explorer", now.AddMinutes(-40)),
            new("lib-2", "VGGT: Visual Geometry Grounded Transformer", "PDF", "Vision 3D", "À lire", "Article · Vision 3D", "/app/explorer", now.AddHours(-6)),
            new("lib-3", "No Pose, No Problem", "PDF", "Vision 3D", "À lire", "Article · Reconstruction 3D", "/app/explorer", now.AddDays(-1)),
            new("lib-4", "Journal des essais — Banc optique", "DOC", "Scanner 3D de bureau", "En cours", "Document local · Prototype", "/app/projets/proj-scanner-3d", now.AddHours(-3))
        };

        return new StudyStudioSnapshot(
            isWindows ? UiPreferences.WindowsDefault : UiPreferences.WebDefault,
            [nbVision, nbSystems],
            [note1, note2, note3],
            [scannerProject, articleProject, webProject],
            sessions,
            library);
    }

    /// <summary>Exporte tous les carnets et notes d'étude en un document Markdown propre et portable.</summary>
    public string ExportNotesMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Carnets d'étude — GPOE26");
        sb.AppendLine();
        sb.AppendLine($"Exporté le {DateTime.Now:dd/MM/yyyy à HH:mm}");
        sb.AppendLine();

        var projectsById = Projects.ToDictionary(p => p.Id, p => p.Title, StringComparer.OrdinalIgnoreCase);
        foreach (var nb in Notebooks)
        {
            sb.AppendLine($"## Carnet : {nb.Title}");
            if (!string.IsNullOrWhiteSpace(nb.Description))
            {
                sb.AppendLine();
                sb.AppendLine($"> {nb.Description}");
            }
            sb.AppendLine();
            var notes = Notes.Where(n => string.Equals(n.NotebookId, nb.Id, StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(n => n.UpdatedAt)
                             .ToList();
            if (notes.Count == 0)
            {
                sb.AppendLine("_Aucune note dans ce carnet._");
                sb.AppendLine();
                continue;
            }

            foreach (var note in notes)
            {
                sb.AppendLine($"### {note.Title}");
                var meta = new List<string> { $"Statut : {note.Status}" };
                if (!string.IsNullOrWhiteSpace(note.SourceRef)) meta.Add($"Source : {note.SourceRef}");
                if (!string.IsNullOrWhiteSpace(note.LinkedProjectId) && projectsById.TryGetValue(note.LinkedProjectId, out var projTitle))
                    meta.Add($"Projet : {projTitle}");
                if (note.CreatedByAgent) meta.Add("Proposée par l'agent");
                sb.AppendLine($"_{string.Join(" · ", meta)}_");
                sb.AppendLine();
                sb.AppendLine(note.Content.Trim());
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Fusionne un état reçu du serveur avec l'état local en préservant les réglages visuels propres à la plateforme
    /// (ex. OpenCode Sombre sur Windows vs Bleu Nuit &amp; Blanc sur Web) tout en synchronisant carnets, notes, projets,
    /// sessions, bibliothèque et préférences d'étude partagées.
    /// </summary>
    public StudyStudioSnapshot MergeWithRemote(StudyStudioSnapshot remote, bool isWindows)
    {
        var mergedPrefs = Preferences.Normalized(isWindows) with
        {
            PdfTypography = remote.Preferences.Normalized(isWindows).PdfTypography,
            AgentNoteProposals = remote.Preferences.Normalized(isWindows).AgentNoteProposals
        };

        return new StudyStudioSnapshot(
            Preferences: mergedPrefs,
            Notebooks: MergeItems(Notebooks, remote.Notebooks, x => x.Id, x => x.UpdatedAt, 60),
            Notes: MergeItems(Notes, remote.Notes, x => x.Id, x => x.UpdatedAt, 500),
            Projects: MergeItems(Projects, remote.Projects, x => x.Id, x => x.UpdatedAt, 100),
            Sessions: MergeItems(Sessions, remote.Sessions, x => x.Id, x => x.UpdatedAt, 50),
            LibraryItems: MergeItems(LibraryItems, remote.LibraryItems, x => x.Id, x => x.UpdatedAt, 300));
    }

    /// <summary>
    /// Adopte l'état serveur sur un nouvel appareil (sans polluer le compte avec les données de démonstration locales),
    /// tout en conservant le thème, la police et la densité propres à la plateforme (Windows OpenCode vs Web Bleu Nuit).
    /// </summary>
    public StudyStudioSnapshot AdoptRemote(StudyStudioSnapshot remote, bool isWindows)
    {
        var platformPrefs = Preferences.Normalized(isWindows) with
        {
            PdfTypography = remote.Preferences.Normalized(isWindows).PdfTypography,
            AgentNoteProposals = remote.Preferences.Normalized(isWindows).AgentNoteProposals
        };
        return remote with { Preferences = platformPrefs };
    }

    /// <summary>Indique si l'état local contient des éléments créés ou modifiés plus récemment que l'état serveur.</summary>
    public bool HasNewerLocalContent(StudyStudioSnapshot remote) =>
        HasNewer(Notebooks, remote.Notebooks, x => x.Id, x => x.UpdatedAt)
        || HasNewer(Notes, remote.Notes, x => x.Id, x => x.UpdatedAt)
        || HasNewer(Projects, remote.Projects, x => x.Id, x => x.UpdatedAt)
        || HasNewer(Sessions, remote.Sessions, x => x.Id, x => x.UpdatedAt)
        || HasNewer(LibraryItems, remote.LibraryItems, x => x.Id, x => x.UpdatedAt);

    private static bool HasNewer<T>(
        IReadOnlyList<T> local,
        IReadOnlyList<T> remote,
        Func<T, string> getId,
        Func<T, DateTime> getUpdatedAt)
    {
        var remoteMap = remote.ToDictionary(getId, getUpdatedAt, StringComparer.OrdinalIgnoreCase);
        foreach (var item in local)
        {
            if (!remoteMap.TryGetValue(getId(item), out var remoteAt) || getUpdatedAt(item) > remoteAt)
                return true;
        }
        return false;
    }

    private static List<T> MergeItems<T>(
        IReadOnlyList<T> local,
        IReadOnlyList<T> remote,
        Func<T, string> getId,
        Func<T, DateTime> getUpdatedAt,
        int limit)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in local)
            map[getId(item)] = item;
        foreach (var item in remote)
        {
            var id = getId(item);
            if (!map.TryGetValue(id, out var existing) || getUpdatedAt(item) >= getUpdatedAt(existing))
                map[id] = item;
        }
        return map.Values.OrderByDescending(getUpdatedAt).Take(limit).ToList();
    }
}

/// <summary>Enveloppe de synchronisation retournée par GET/PUT /api/studio.</summary>
public sealed record StudyStudioSyncEnvelope(
    bool Initialized,
    int Revision,
    DateTime UpdatedAt,
    StudyStudioSnapshot State);

public sealed record ProposedPlanResult(
    string TargetStepTitle,
    string Title,
    List<string> Items,
    string? SourceNoteTitle = null,
    bool IsNewStep = false,
    string? NewStepDescription = null);

public sealed record ProposedNoteResult(
    string Title,
    string Content,
    string Status,
    string? SourceRef = null);

public sealed record ProposedDeliverableResult(
    string Title,
    string Kind,
    string Content);

public sealed record ProjectAssistResult(
    string Reply,
    ProposedPlanResult? Proposal,
    ProposedNoteResult? ProposedNote,
    ProposedDeliverableResult? ProposedDeliverable,
    string? Model,
    bool UsedFallback);

public sealed record ProposeNoteResult(
    ProposedNoteResult Note,
    string? Model,
    bool UsedFallback);

public sealed record DocumentAskTurn(string Role, string Content);

public sealed record AskDocumentResult(
    string Reply,
    List<int> CitedPages,
    ProposedNoteResult? ProposedNote,
    string? Model,
    bool UsedFallback);


