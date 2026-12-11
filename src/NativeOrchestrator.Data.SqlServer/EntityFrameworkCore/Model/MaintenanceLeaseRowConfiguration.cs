using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace NativeOrchestrator.Data.SqlServer;

internal sealed class MaintenanceLeaseRowConfiguration : IEntityTypeConfiguration<MaintenanceLeaseRow>
{
  public void Configure(EntityTypeBuilder<MaintenanceLeaseRow> builder)
  {
    builder.ToTable(SagaModel.MaintenanceLeasesTable, SagaModel.Schema);

    builder.HasKey(l => l.TaskName);

    builder.Property(l => l.TaskName).HasMaxLength(SagaModel.TaskNameLength).ValueGeneratedNever();
    builder.Property(l => l.Owner).HasMaxLength(SagaModel.OwnerLength);
  }
}
