using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.SharedKernel.Persistence;

namespace NamViet.ERP.Modules.Identity.Infrastructure.Persistence;

public class IdentityDbContext(DbContextOptions<IdentityDbContext> options)
    : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>(options)
{
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<SystemErrorLog> SystemErrorLogs => Set<SystemErrorLog>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.HasDefaultSchema("identity");
        builder.RegisterVietnameseTextSearch(Database);

        builder.Entity<ApplicationUser>(e =>
        {
            e.ToTable("users");
            e.Property(u => u.EmployeeCode).HasMaxLength(50).IsRequired();
            e.Property(u => u.Name).HasMaxLength(255).IsRequired();
            e.HasIndex(u => u.EmployeeCode).IsUnique();
            e.HasIndex(u => u.DepartmentId);
        });

        builder.Entity<ApplicationRole>(e =>
        {
            e.ToTable("roles");
            e.Property(r => r.Description).HasMaxLength(255);
            e.Property(r => r.Module).HasMaxLength(50).HasDefaultValue("General");
        });

        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");

        builder.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(t => t.Id);
            e.Property(t => t.Token).HasMaxLength(512);
            e.Property(t => t.TokenHash).HasMaxLength(64);
            e.Property(t => t.ReplacedByTokenHash).HasMaxLength(64);
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasOne(t => t.User)
             .WithMany(u => u.RefreshTokens)
             .HasForeignKey(t => t.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SystemErrorLog>(e =>
        {
            e.ToTable("system_error_logs");
            e.HasKey(x => x.Id);
            e.Property(x => x.TraceId).HasMaxLength(40).IsRequired();
            e.Property(x => x.ErrorCode).HasMaxLength(100).IsRequired();
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.UserMessage).HasMaxLength(1000).IsRequired();
            e.Property(x => x.TechnicalDetail).HasMaxLength(4000).IsRequired();
            e.Property(x => x.ConstraintName).HasMaxLength(200);
            e.Property(x => x.HttpMethod).HasMaxLength(16).IsRequired();
            e.Property(x => x.RequestPath).HasMaxLength(500).IsRequired();
            e.Property(x => x.UserName).HasMaxLength(200);
            e.Property(x => x.UserEmail).HasMaxLength(200);
            e.Property(x => x.ResolvedByName).HasMaxLength(200);
            e.Property(x => x.ResolutionNote).HasMaxLength(1000);
            e.HasIndex(x => x.TraceId).IsUnique();
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.ErrorCode);
            e.HasIndex(x => x.IsResolved);
        });
    }
}
