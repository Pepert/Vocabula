using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Vocabula.Core.Domain;

namespace Vocabula.Infrastructure.Persistence.Configurations;

public sealed class WhitelistedUserConfiguration : IEntityTypeConfiguration<WhitelistedUser>
{
    public void Configure(EntityTypeBuilder<WhitelistedUser> builder)
    {
        builder.ToTable("whitelisted_users");

        builder.HasKey(u => u.UserId);

        builder.Property(u => u.UserId)
            .HasColumnName("user_id")
            .IsRequired();

        builder.Property(u => u.Note)
            .HasColumnName("note")
            .HasMaxLength(500);

        builder.Property(u => u.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();
    }
}
