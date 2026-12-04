using ERS_Intergration.Models;
using Microsoft.EntityFrameworkCore;

namespace ERS_Intergration.DataContext
{
    public class EmaDbContext : DbContext
    {
        public EmaDbContext(DbContextOptions<EmaDbContext> options)
            : base(options)
        {
        }

        public virtual DbSet<Zaud> Zaud { get; set; }
        public virtual DbSet<Zemp> Zemp { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Zaud>(entity =>
            {
                entity.HasKey("AuditNr"); // or HasKey(...) if ZAUD has a primary key
                entity.ToTable("ZAUD");
                entity.Property(e => e.DocEntry).HasMaxLength(50);
                entity.Property(e => e.UserCode).HasMaxLength(50);
            });

            modelBuilder.Entity<Zemp>(entity =>
            {
                entity.HasKey(e => e.PersonnelCode); // or appropriate key
                entity.ToTable("ZEMP");
                entity.Property(e => e.PersonnelCode).HasMaxLength(50);
                entity.Property(e => e.Name).HasMaxLength(200);
            });
        }
    }
}