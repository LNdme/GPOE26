using Cours.Model;
using Microsoft.EntityFrameworkCore;

namespace Cours.Data
{
    public class CoursContext(DbContextOptions<CoursContext> options) : DbContext(options)
    {
        public DbSet<Course> Courses => Set<Course>();
        public DbSet<CourseSection> CourseSections => Set<CourseSection>();
        public DbSet<CourseSource> CourseSources => Set<CourseSource>();
        public DbSet<CourseLabSuggestion> LabSuggestions => Set<CourseLabSuggestion>();
        public DbSet<CourseFeedback> Feedback => Set<CourseFeedback>();
        public DbSet<CourseVersion> CourseVersions => Set<CourseVersion>();
        public DbSet<CourseAnnotation> CourseAnnotations => Set<CourseAnnotation>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Course>(entity =>
            {
                entity.Property(c => c.Title).HasMaxLength(200);
                entity.Property(c => c.Subject).HasMaxLength(100);

                // Stocker l'enum comme string en DB
                entity.Property(c => c.ContentType).HasConversion<string>();
                entity.Property(c => c.Status).HasConversion<string>();

                // Index pour retrouver rapidement les cours d'un utilisateur
                entity.HasIndex(c => c.OwnerId);

                // Index composite pour filtrer par utilisateur ET matière
                entity.HasIndex(c => new { c.OwnerId, c.Subject });
                entity.HasIndex(c => c.WorkspaceId);

                // Relation 1-N : Course → Sections (cascade delete)
                entity.HasMany(c => c.Sections)
                      .WithOne(s => s.Course)
                      .HasForeignKey(s => s.CourseId)
                      .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(c => c.Sources)
                      .WithOne(s => s.Course)
                      .HasForeignKey(s => s.CourseId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<CourseSource>(entity =>
            {
                entity.Property(source => source.Kind).HasConversion<string>();
                entity.Property(source => source.Title).HasMaxLength(200);
                entity.HasIndex(source => new { source.CourseId, source.ImportedAt });
            });

            modelBuilder.Entity<CourseLabSuggestion>(entity =>
            {
                entity.ToTable("CourseLabSuggestions");
                entity.Property(s => s.Id).ValueGeneratedNever();
                entity.HasIndex(s => new { s.CourseId, s.Status });
            });

            modelBuilder.Entity<CourseFeedback>(entity =>
            {
                entity.ToTable("CourseFeedback");
                entity.HasKey(f => new { f.CourseId, f.UserId });
            });

            modelBuilder.Entity<CourseSection>(entity =>
            {
                entity.Property(s => s.Type).HasConversion<string>();
                entity.HasIndex(s => new { s.CourseId, s.Order });
            });

            modelBuilder.Entity<CourseVersion>(entity =>
            {
                entity.ToTable("CourseVersions");
                entity.HasIndex(v => new { v.CourseId, v.VersionNumber }).IsUnique();
                entity.HasOne(v => v.Course)
                      .WithMany()
                      .HasForeignKey(v => v.CourseId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<CourseAnnotation>(entity =>
            {
                entity.ToTable("CourseAnnotations");
                entity.HasIndex(a => new { a.CourseId, a.UserId, a.PageNumber });
                entity.HasOne(a => a.Course)
                      .WithMany()
                      .HasForeignKey(a => a.CourseId)
                      .OnDelete(DeleteBehavior.Cascade);
            });
        }
    }
}
