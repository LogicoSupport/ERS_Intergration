using Microsoft.EntityFrameworkCore;

namespace ERS_Intergration.Models
{
    // Minimal SAP B1 entities for refunds: only the columns the refund mapper and AutoPushService read.
    // Match each property type to the same-named column on your existing Oinv / Inv1 classes
    // (for example UserSign: use whatever type Oinv.UserSign has).

    /// <summary>A/R Credit Memo header (ORIN, ObjType 14)</summary>
    public class Orin
    {
        public int DocEntry { get; set; }
        public int? DocNum { get; set; }
        public string? Canceled { get; set; }      // 'N' normal, 'Y' cancelled, 'C' SAP's cancellation document
        public DateTime? CreateDate { get; set; }
        public DateTime? UpdateDate { get; set; }
        public short? UserSign { get; set; }
        public string? CardName { get; set; }
        public string? LicTradNum { get; set; }
        public string? Address { get; set; }
        public decimal? DocTotal { get; set; }
    }

    /// <summary>A/R Credit Memo lines (RIN1). BaseType 13 + BaseEntry = the A/R invoice the line was copied from.</summary>
    public class Rin1
    {
        public int DocEntry { get; set; }
        public int LineNum { get; set; }
        public int? BaseType { get; set; }
        public int? BaseEntry { get; set; }
        public int? BaseLine { get; set; }
        public string? ItemCode { get; set; }
        public string? Dscription { get; set; }
        public string? UnitMsr { get; set; }
        public decimal? Quantity { get; set; }
        public decimal? Price { get; set; }
        public decimal? LineTotal { get; set; }
        public decimal? GTotal { get; set; }
        public string? VatGroup { get; set; }
    }
}

/*
 ---- Add to SapDbContext ------------------------------------------------------------------------

 public virtual DbSet<Orin> Orin { get; set; }
 public virtual DbSet<Rin1> Rin1 { get; set; }

 // inside OnModelCreating (skip the ToTable/HasKey lines if you configure Oinv/Inv1 differently):
 modelBuilder.Entity<Orin>(e => { e.ToTable("ORIN"); e.HasKey(x => x.DocEntry); });
 modelBuilder.Entity<Rin1>(e => { e.ToTable("RIN1"); e.HasKey(x => new { x.DocEntry, x.LineNum }); });

 ---- Add to AutoPushOptions ---------------------------------------------------------------------

 public bool RefundsEnabled { get; set; } = false;   // appsettings: "AutoPush": { "RefundsEnabled": false }
*/
