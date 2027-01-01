namespace User.Model
{
    public class AppUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>
        /// Adresse e-mail unique. Facultative pour un élève entré par son code personnel :
        /// il se connecte alors avec son nom d'utilisateur.
        /// </summary>
        public string? Email { get; set; }

        public required string Username { get; set; }

        /// <summary>
        /// Le mot de passe n'est JAMAIS stocké en clair (hash BCrypt).
        /// Null pour les comptes créés uniquement via un fournisseur OAuth (Google / GitHub).
        /// </summary>
        public string? PasswordHash { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;



        // ─── Informations contextuelles pour le LLM ───────────────────────────────
        // Ces champs seront embarqués dans le JWT (claims) → les autres services
        // (chat, quiz) les liront directement sans appeler la DB User.

        /// <summary>Élève, Enseignant ou Parent : ce que la personne fait sur la plateforme.</summary>
        public UserRole Role { get; set; } = UserRole.Student;

        /// <summary>
        /// Administrateur : gère le site, la plateforme (abonnements, licences) et les accès.
        /// C'est un droit ajouté au compte, comme SiteEditor : un enseignant nommé administrateur reste enseignant
        /// et garde ses classes, ses cours et ses évaluations.
        /// </summary>
        public bool IsAdmin { get; set; }

        /// <summary>
        /// Niveau scolaire de l'élève (ex: "3ème", "Terminale", "Licence 1").
        /// Null si l'utilisateur est un enseignant.
        /// Spécialité de l'enseignant (ex: "Mathématiques", "Physique", "Littérature")
        /// filière de l'étudiant (ex: "ESF", "Electronique", "F4").
        /// Le LLM adaptera la complexité de ses réponses à ce niveau.
        /// </summary>
        public string? Level { get; set; }
        public string? Specialite { get; set; }
        public string? Filiere { get; set; }

        /// <summary>Secondaire ou supérieur : règle le niveau d'exigence du tuteur et des exercices.</summary>
        public EducationStage? Stage { get; set; }



        /// <summary>Préférence de langue pour les réponses du LLM</summary>
        public string Language { get; set; } = "fr";

        // ─── Profil d'apprentissage (élève) — rempli pendant l'inscription guidée ──

        /// <summary>Sous-système éducatif camerounais (francophone / anglophone)</summary>
        public SchoolSubSystem? SubSystem { get; set; }

        /// <summary>Examen visé (ex: "BEPC", "Baccalauréat", "GCE A Level")</summary>
        public string? ExamTarget { get; set; }
        public DateOnly? ExamDate { get; set; }

        /// <summary>Matières que l'élève veut renforcer</summary>
        public List<string> FocusSubjects { get; set; } = new();

        /// <summary>Types de document choisis explicitement pour les recommandations.</summary>
        public List<string> RecommendationDocumentTypes { get; set; } = new();

        /// <summary>Thèmes de lecture ou d'étude déclarés explicitement.</summary>
        public List<string> RecommendationInterests { get; set; } = new();

        /// <summary>Opt-in persistant pour l'historique d'actions de recommandation.</summary>
        public bool RecommendationHistoryEnabled { get; set; }

        /// <summary>Temps d'étude quotidien visé, en minutes</summary>
        public int? DailyStudyMinutes { get; set; }

        /// <summary>
        /// Code personnel que l'élève communique à son parent pour être rattaché.
        /// Null pour les autres rôles.
        /// </summary>
        public string? LinkCode { get; set; }

        // ─── Contexte d'apprentissage (lot B1) ─────────────────────────────────────
        // Null = pas encore choisi : la valeur est alors déduite des champs ci-dessus (cf. LearningContextRules.Resolve).

        /// <summary>Pays (ISO 3166-1, deux lettres), « ZZ » pour un pays sans préréglage.</summary>
        public string? Country { get; set; }

        /// <summary>Système ou filière d'enseignement, en texte libre et facultatif (ex. « Sous-système anglophone »).</summary>
        public string? EducationSystem { get; set; }

        public LevelBand? LevelBand { get; set; }
        public LearningGoal? LearningGoal { get; set; }
        public GradeScale? GradeScale { get; set; }

        /// <summary>Fuseau IANA de la personne (ex. « America/Mexico_City »).</summary>
        public string? TimeZone { get; set; }

        /// <summary>
        /// Année de naissance, facultative (lot J3, choix T3) : sert seulement à savoir si la personne peut retirer
        /// elle-même un partage. Sans réponse, la majorité est réputée (VisibilityRules.IsDeemedAdult).
        /// </summary>
        public int? BirthYear { get; set; }

        // ─── Profil enseignant ────────────────────────────────────────────────────

        public List<string> TeachingSubjects { get; set; } = new();

        /// <summary>Établissement scolaire, autre institution, ou à son compte</summary>
        public TeachingContext? TeachingContext { get; set; }

        /// <summary>
        /// Structure de rattachement vérifiée : renseignée quand l'utilisateur
        /// active la clé de licence d'une organisation.
        /// </summary>
        public Guid? OrganizationId { get; set; }

        /// <summary>Nom déclaré à l'inscription (non vérifié) quand il n'y a pas de clé</summary>
        public string? OrganizationName { get; set; }

        /// <summary>
        /// Éditeur du site de l'établissement : peut publier actualités, événements, activités et équipe,
        /// sans être administrateur. Indépendant du rôle (un enseignant peut être éditeur).
        /// </summary>
        public bool SiteEditor { get; set; }

        /// <summary>
        /// Connecté avec un code personnel (première connexion par matricule, ou code de reconnexion donné par
        /// l'établissement) : l'élève doit choisir son mot de passe avant d'aller plus loin.
        /// </summary>
        public bool MustChangePassword { get; set; }

        // ─── Vérification d'e-mail (lot B12) & métadonnées ───────────────────────
        public bool EmailVerified { get; set; }
        public DateTime? EmailVerifiedAt { get; set; }
        public DateTime? LastLoginAt { get; set; }
    }

    /// <summary>Enseignement secondaire (élève) ou supérieur (étudiant).</summary>
    public enum EducationStage
    {
        Secondary,
        Higher
    }

    /// <summary>
    /// Rôle sur la plateforme. L'administration n'en fait pas partie : c'est le droit AppUser.IsAdmin.
    /// (Une ancienne valeur « Admin » en base est convertie au démarrage, cf. UserSchema.)
    /// </summary>
    public enum UserRole
    {
        Student,
        Teacher,
        Parent
    }

    public enum SchoolSubSystem
    {
        Francophone,
        Anglophone
    }

    public enum TeachingContext
    {
        /// <summary>Collège, lycée, université…</summary>
        School,
        /// <summary>Entreprise, startup, centre de formation, ONG…</summary>
        Institution,
        /// <summary>Répétiteur, cours particuliers</summary>
        Independent
    }
}
