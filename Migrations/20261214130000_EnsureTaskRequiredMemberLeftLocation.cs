using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TODOLISTAPI.Models;

#nullable disable

namespace TODOLISTAPI.Migrations;

/// <summary>
/// Repairs databases where TaskRequiredMembers was created before the
/// departure-status column was added, including databases whose earlier
/// arrival migration is already recorded as applied.
/// </summary>
[DbContext(typeof(TodoSmartAlertsContext))]
[Migration("20261214130000_EnsureTaskRequiredMemberLeftLocation")]
public sealed class EnsureTaskRequiredMemberLeftLocation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NULL
    THROW 51000, 'TaskRequiredMembers is missing. Apply the group arrival migration before this repair.', 1;

IF COL_LENGTH(N'dbo.TaskRequiredMembers', N'LeftLocation') IS NULL
    ALTER TABLE dbo.TaskRequiredMembers
        ADD LeftLocation bit NOT NULL
            CONSTRAINT DF_TaskRequiredMembers_LeftLocation DEFAULT (0) WITH VALUES;
""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Keep the column and its data on rollback. The original arrival
        // migration also preserves this table during rollback.
    }
}
