using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DataAccessLayer.Configurations;

public class PassConfiguration : IEntityTypeConfiguration<Pass>
{
    public void Configure(EntityTypeBuilder<Pass> builder)
    {
        builder.ToTable("passes");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.UserId).HasColumnName("user_id");
        // решение: Остаток служит токеном конкурентности EF, чтобы защитить списание без изменения схемы БД.
        builder.Property(x => x.RemainingVisits).HasColumnName("remaining_visits").IsConcurrencyToken();
        builder.Property(x => x.ValidUntil).HasColumnName("valid_until").HasColumnType("date");

        builder
            .HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId);
    }
}
