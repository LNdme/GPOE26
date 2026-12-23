using System.ComponentModel.DataAnnotations.Schema;

namespace User.Model
{
    /// <summary>
    /// Abonnement Premium (modèle freemium : les cours partagés restent gratuits).
    ///
    /// - StudentPremium / Teacher : payé par l'utilisateur lui-même (OwnerUserId / PayerUserId) ;
    ///   une place (<see cref="SubscriptionSeat"/>) est attribuée automatiquement à l'activation.
    /// - Family : payé par un payeur familial ; places attribuables directement (<see cref="SubscriptionSeat"/>)
    ///   ou via une clé partagée (<see cref="SubscriptionKey"/>).
    /// - OrganizationLicense : acheté par un établissement ou une organisation.
    ///
    /// Le paiement réel sera branché quand un prestataire sera choisi : en attendant, un abonnement acheté reste
    /// en PendingPayment jusqu'à son activation (nettoyé automatiquement après 30 jours s'il reste orphelin).
    /// </summary>
    public class Subscription
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public SubscriptionPlan Plan { get; set; }

        public BillingPeriod Period { get; set; } = BillingPeriod.Monthly;

        public SubscriptionStatus Status { get; set; } = SubscriptionStatus.PendingPayment;

        /// <summary>Payeur de l'abonnement — null pour une licence d'organisation sans payeur individuel.</summary>
        public Guid? OwnerUserId { get; set; }

        /// <summary>Alias métier du payeur (lot P4), mappé sur OwnerUserId pour compatibilité SQL.</summary>
        [NotMapped]
        public Guid? PayerUserId
        {
            get => OwnerUserId;
            set => OwnerUserId = value;
        }

        public Guid? OrganizationId { get; set; }

        /// <summary>Nombre de places : bénéficiaires couverts (Family) ou comptes couverts (licence)</summary>
        public int Seats { get; set; } = 1;

        /// <summary>Places occupées (licence d'espace).</summary>
        public int SeatsUsed { get; set; }

        /// <summary>Plafond d'enseignants d'une licence ; vide : sans plafond.</summary>
        public int? TeacherSeats { get; set; }

        public DateTime? StartsAt { get; set; }

        public DateTime? EndsAt { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public bool IsCurrent(DateTime now) =>
            Status is SubscriptionStatus.Active or SubscriptionStatus.Trial
            && EndsAt is not null && EndsAt > now;
    }

    /// <summary>
    /// Attribution directe d'une place d'abonnement à un bénéficiaire (lot P4 : Payeur & Places).
    /// Permet au payeur d'attribuer ou reprendre une place sans clé partagée obligatoire.
    /// </summary>
    public class SubscriptionSeat
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid SubscriptionId { get; set; }
        public Subscription Subscription { get; set; } = null!;

        public Guid UserId { get; set; }

        public Guid? AssignedByUserId { get; set; }

        public DateTime AssignedAt { get; set; } = DateTime.UtcNow;

        public DateTime? RevokedAt { get; set; }

        [NotMapped]
        public bool IsActive => RevokedAt is null;
    }

    /// <summary>
    /// Clé d'abonnement à partager (ex: "FAM-7Q2K-9XRM").
    /// Chaque activation consomme une place jusqu'à MaxUses.
    /// </summary>
    public class SubscriptionKey
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public required string Code { get; set; }

        public Guid SubscriptionId { get; set; }
        public Subscription Subscription { get; set; } = null!;

        public int MaxUses { get; set; } = 1;

        public int UsedCount { get; set; }

        public bool IsRevoked { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>Activation d'une clé par un utilisateur — c'est elle qui lui donne l'accès Premium</summary>
    public class KeyRedemption
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid KeyId { get; set; }
        public SubscriptionKey Key { get; set; } = null!;

        public Guid UserId { get; set; }

        public DateTime RedeemedAt { get; set; } = DateTime.UtcNow;
    }

    public enum SubscriptionPlan
    {
        StudentPremium,
        Family,
        Teacher,
        OrganizationLicense
    }

    public enum BillingPeriod
    {
        Monthly,
        Yearly
    }

    public enum SubscriptionStatus
    {
        PendingPayment,
        Trial,
        Active,
        Expired,
        Cancelled
    }
}
