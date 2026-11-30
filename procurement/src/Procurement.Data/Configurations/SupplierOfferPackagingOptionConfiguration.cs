using System.Data.Entity.ModelConfiguration;
using Procurement.Core.Entities;

namespace Procurement.Data.Configurations
{
    public class SupplierOfferPackagingOptionConfiguration : EntityTypeConfiguration<SupplierOfferPackagingOption>
    {
        public SupplierOfferPackagingOptionConfiguration()
        {
            ToTable("UniPro_Procurement_SupplierOfferPackaging");
            HasKey(p => p.Id);
        }
    }
}
