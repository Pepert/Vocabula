using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Vocabula.Core.Domain;

namespace Vocabula.Infrastructure.Persistence.Configurations;

public sealed class WhitelistedEmailConfiguration : IEntityTypeConfiguration<WhitelistedEmail>
{
    public void Configure(EntityTypeBuilder<WhitelistedEmail> builder)
    {
        builder.ToTable("whitelisted_emails");

        builder.HasKey(e => e.Email);

        builder.Property(e => e.Email)
            .HasColumnName("email")
            .HasMaxLength(320)
            .IsRequired();

        builder.Property(e => e.Note)
            .HasColumnName("note")
            .HasMaxLength(500);

        builder.Property(e => e.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();
    }
}
