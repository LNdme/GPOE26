using GPOE26.ApiService.Model;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.ApiService.Data
{
    public class ApiServiceContext : DbContext
    {
        public ApiServiceContext(DbContextOptions<ApiServiceContext> options) : base(options)
        {
        }
        public DbSet<NewArticle> NewsArticles { get; set; }
        public DbSet<SchoolEvent> Events { get; set; }
        public DbSet<Speech> Speeches { get; set; }
        public DbSet<SchoolActivity> Activities { get; set; }
        public DbSet<Hierarchy> Hierarchies { get; set; } 
        public DbSet<Contact> Contacts { get; set; }
        public DbSet<SubscriptionPlan> SubscriptionPlans { get; set; }
        public DbSet<ResearcherFollow> ResearcherFollows { get; set; }
        public DbSet<UserStudyStudio> StudyStudios { get; set; }
        public DbSet<StudyDocument> StudyDocuments { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SubscriptionPlan>(plan =>
            {
                plan.HasIndex(p => p.Code).IsUnique();
                plan.OwnsMany(p => p.Features, features => features.ToJson());
            });

            modelBuilder.Entity<ResearcherFollow>(follow =>
            {
                follow.HasIndex(f => new { f.UserId, f.ResearcherId }).IsUnique();
            });

            modelBuilder.Entity<UserStudyStudio>(studio =>
            {
                studio.ToTable("UserStudyStudios");
                studio.HasKey(s => s.UserId);
                studio.Property(s => s.StateJson).HasColumnType("jsonb");
            });

            modelBuilder.Entity<StudyDocument>(doc =>
            {
                doc.ToTable("UserStudyDocuments");
                doc.HasKey(d => d.Id);
                doc.HasIndex(d => d.UserId);
            });
        }
    }
}
