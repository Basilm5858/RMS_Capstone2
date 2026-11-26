using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Data
{
    public class ApplicationDbContext : DbContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        public DbSet<Employee> Employees { get; set; }
        public DbSet<EmployeeLevel> EmployeeLevels { get; set; }
        public DbSet<Status> Statuses { get; set; }
        public DbSet<TransactionType> TransactionTypes { get; set; }
        public DbSet<Transaction> Transactions { get; set; }
        public DbSet<AuthSession> AuthSessions { get; set; }
        public DbSet<LoginAttempt> LoginAttempts { get; set; }
        public DbSet<MedicalDocument> MedicalDocuments { get; set; }
        public DbSet<RequestDecisionAudit> RequestDecisionAudit { get; set; }

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            // Require every non-PK index to be declared explicitly so unreviewed FK convention indexes cannot drift between fresh and legacy databases.
            configurationBuilder.Conventions.Remove(typeof(ForeignKeyIndexConvention));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Employee Configuration
            modelBuilder.Entity<Employee>(entity =>
            {
                entity.ToTable(tb => tb.UseSqlOutputClause(false));
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
                entity.HasIndex(e => e.Code).IsUnique();
                entity.HasIndex(e => e.DepartmentID).HasDatabaseName("IX_Employees_DepartmentID");
                entity.HasIndex(e => e.ManagerId).HasDatabaseName("IX_Employees_ManagerId");
                entity.Property(e => e.EmployeeRole).HasDefaultValue(EmployeeRole.Employee);
                entity.Property(e => e.IsDeleted).HasDefaultValue(false);
                entity.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_RMS_Employees_EmploymentDate", "[DateOfEmployment] <= CONVERT(date, GETDATE())");
                    t.HasCheckConstraint("CK_RMS_Employees_ManagerNotSelf", "[ManagerId] IS NULL OR [ManagerId] <> [Id]");
                    t.HasCheckConstraint("CK_RMS_Employees_Role", "[EmployeeRole] IN (0,1)");
                    t.HasCheckConstraint("CK_RMS_Employees_PasswordNotEmpty", "LEN(LTRIM(RTRIM([Password]))) > 0");
                });

                entity.HasOne(e => e.EmployeeLevel)
                    .WithMany(el => el.Employees)
                    .HasForeignKey(e => e.EmployeeLevelId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(e => e.Manager)
                    .WithMany(m => m.Subordinates)
                    .HasForeignKey(e => e.ManagerId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(e => e.Department)
                    .WithMany(d => d.Employees)
                    .HasForeignKey(e => e.DepartmentID)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // EmployeeLevel Configuration
            modelBuilder.Entity<EmployeeLevel>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
            });

            // Status Configuration
            modelBuilder.Entity<Status>(entity =>
            {
                entity.ToTable(tb => tb.UseSqlOutputClause(false));
                entity.HasKey(s => s.Id);
                entity.Property(s => s.Id).ValueGeneratedOnAdd();
            });

            // TransactionType Configuration
            modelBuilder.Entity<TransactionType>(entity =>
            {
                entity.HasKey(t => t.Id);
                entity.Property(t => t.Id).ValueGeneratedNever();
                entity.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_RMS_TransactionTypes_Unit", "[Unit] > 0");
                    t.HasCheckConstraint("CK_RMS_TransactionTypes_Sign", "[Sign] IN (-1,0,1)");
                });
            });

            // Transaction Configuration
            modelBuilder.Entity<Transaction>(entity =>
            {
                entity.ToTable(tb => tb.UseSqlOutputClause(false));
                entity.HasKey(t => t.Id);
                entity.Property(t => t.Id).ValueGeneratedNever();
                entity.Property(t => t.LeaveRationale).HasMaxLength(500);
                entity.ToTable(t => t.HasCheckConstraint("CK_RMS_Transactions_Dates", "[EndDate] >= [StartDate]"));
                entity.HasIndex(t => new { t.EmployeeId, t.StartDate, t.EndDate })
                    .HasDatabaseName("IX_RMS_Transactions_Employee_Dates")
                    .IncludeProperties(t => t.StatusID);
                entity.HasIndex(t => new { t.StatusID, t.StartDate })
                    .HasDatabaseName("IX_RMS_Transactions_Status_Start")
                    .IncludeProperties(t => new { t.EmployeeId, t.EndDate });
                entity.Property(t => t.CreationDate).HasDefaultValueSql("GETDATE()");

                entity.HasOne(t => t.Employee)
                    .WithMany(e => e.Transactions)
                    .HasForeignKey(t => t.EmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(t => t.SubstituteEmployee)
                    .WithMany(e => e.SubstituteTransactions)
                    .HasForeignKey(t => t.SubstituteEmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(t => t.TransactionType)
                    .WithMany(tt => tt.Transactions)
                    .HasForeignKey(t => t.TransactionTypesID)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(t => t.Status)
                    .WithMany(s => s.Transactions)
                    .HasForeignKey(t => t.StatusID)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<AuthSession>(entity =>
            {
                entity.HasKey(s => s.Id);
                entity.Property(s => s.Id).ValueGeneratedNever();
                entity.Property(s => s.TokenHash).HasColumnType("varbinary(32)");
                entity.HasIndex(s => s.TokenHash).IsUnique().HasDatabaseName("UX_AuthSessions_TokenHash");
                entity.HasIndex(s => new { s.EmployeeId, s.ExpiresUtc })
                    .HasDatabaseName("IX_AuthSessions_EmployeeId_ExpiresUtc");
                entity.ToTable(t => t.HasCheckConstraint("CK_AuthSessions_Expiry", "[ExpiresUtc] > [CreatedUtc]"));
                entity.HasOne(s => s.Employee).WithMany().HasForeignKey(s => s.EmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<LoginAttempt>(entity =>
            {
                entity.ToTable("LoginAttempts", t =>
                {
                    t.HasCheckConstraint("CK_LoginAttempts_Count", "[AttemptCount] BETWEEN 0 AND 6");
                });
                entity.HasKey(l => l.AccountHash);
                entity.Property(l => l.AccountHash).HasColumnType("varbinary(32)").ValueGeneratedNever();
                entity.Property(l => l.WindowStartUtc).HasColumnType("datetime2").IsRequired();
                entity.Property(l => l.AttemptCount).HasColumnType("int").IsRequired();
            });

            modelBuilder.Entity<MedicalDocument>(entity =>
            {
                entity.HasKey(d => d.Id);
                entity.Property(d => d.Id).ValueGeneratedNever();
                entity.Property(d => d.Sha256).HasColumnType("varbinary(32)");
                entity.Property(d => d.Content).HasColumnType("varbinary(max)");
                entity.HasIndex(d => d.TransactionId).HasDatabaseName("IX_MedicalDocuments_TransactionId");
                entity.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_MedicalDocuments_Size", "[SizeBytes] > 0 AND [SizeBytes] <= 10485760");
                    t.HasCheckConstraint("CK_MedicalDocuments_ContentSize", "DATALENGTH([Content])=[SizeBytes]");
                });
                entity.HasOne(d => d.Transaction).WithMany()
                    .HasForeignKey(d => d.TransactionId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(d => d.UploadedByEmployee).WithMany()
                    .HasForeignKey(d => d.UploadedByEmployeeId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<RequestDecisionAudit>(entity =>
            {
                entity.HasKey(a => a.Id);
                entity.Property(a => a.Id).ValueGeneratedNever();
                entity.HasIndex(a => new { a.TransactionId, a.OccurredUtc })
                    .HasDatabaseName("IX_RequestDecisionAudit_TransactionId");
                entity.ToTable(t =>
                {
                    t.HasCheckConstraint("CK_RequestDecisionAudit_Action", "[Action] IN (N'Approve', N'Reject')");
                    t.HasCheckConstraint("CK_RequestDecisionAudit_Transition", "[FromStatusId] <> [ToStatusId]");
                });
                entity.HasOne<Transaction>().WithMany().HasForeignKey(a => a.TransactionId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<Employee>().WithMany().HasForeignKey(a => a.ActorEmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
        }
    }
}
