using System.Data.Entity.ModelConfiguration;
using Procurement.Core.Entities;

namespace Procurement.Data.Configurations
{
    public class ProcurementEventConfiguration : EntityTypeConfiguration<ProcurementEvent>
    {
        public ProcurementEventConfiguration()
        {
            ToTable("UniPro_Procurement_Event");
            HasKey(e => e.Id);

            Property(e => e.EntityType).HasMaxLength(50);
            Property(e => e.EntityId).HasMaxLength(50);
            Property(e => e.EventType).HasMaxLength(50);
            Property(e => e.UserOrSystem).HasMaxLength(100);
            Property(e => e.SupplierCode).HasMaxLength(20);
            Property(e => e.Status).HasMaxLength(20);
            Property(e => e.RequestPayload).HasColumnType("nvarchar(max)");
            Property(e => e.ResponsePayload).HasColumnType("nvarchar(max)");
            Property(e => e.Error).HasColumnType("nvarchar(max)");
        }
    }

    public class SupplierPreferenceConfiguration : EntityTypeConfiguration<SupplierPreference>
    {
        public SupplierPreferenceConfiguration()
        {
            ToTable("UniPro_Procurement_SupplierPreference");
            HasKey(p => p.Id);
            Property(p => p.SupplierCode).HasMaxLength(20).IsRequired();
        }
    }

    public class PackagingPolicyConfiguration : EntityTypeConfiguration<PackagingPolicy>
    {
        public PackagingPolicyConfiguration()
        {
            ToTable("UniPro_Procurement_PackagingPolicy");
            HasKey(p => p.Id);
            Property(p => p.ComponentCategory).HasMaxLength(100).IsRequired();
            Property(p => p.AllowedPackagingCsv).HasMaxLength(200).HasColumnName("AllowedPackaging");
            Property(p => p.ExceptionPackagingCsv).HasMaxLength(200).HasColumnName("ExceptionPackaging");
            Property(p => p.ExceptionPriceThreshold).HasPrecision(18, 4);
            Property(p => p.SurplusPenaltyFactor).HasPrecision(9, 4);
        }
    }

    public class AttritionRuleConfiguration : EntityTypeConfiguration<AttritionRule>
    {
        public AttritionRuleConfiguration()
        {
            ToTable("UniPro_Procurement_AttritionRule");
            HasKey(r => r.Id);
            Property(r => r.AppliesTo).HasMaxLength(100).IsRequired();
            Property(r => r.MinUnitPrice).HasPrecision(18, 4);
            Property(r => r.MaxUnitPrice).HasPrecision(18, 4);
            Property(r => r.Percentage).HasPrecision(9, 4);
        }
    }

    public class ApprovalPolicyConfiguration : EntityTypeConfiguration<ApprovalPolicy>
    {
        public ApprovalPolicyConfiguration()
        {
            ToTable("UniPro_Procurement_ApprovalPolicy");
            HasKey(p => p.Id);
        }
    }
}
