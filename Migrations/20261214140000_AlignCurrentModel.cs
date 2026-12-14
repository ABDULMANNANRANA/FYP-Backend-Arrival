using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TODOLISTAPI.Models;

#nullable disable

namespace TODOLISTAPI.Migrations;

/// <summary>
/// Reconciles columns and indexes that exist in the current EF model but may
/// already have been created manually by older setup scripts. Every operation
/// checks the live schema first so existing rows and objects are preserved.
/// </summary>
public partial class AlignCurrentModel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
IF COL_LENGTH(N'dbo.GroupMembers', N'AddedBy') IS NULL
    ALTER TABLE dbo.GroupMembers ADD AddedBy int NULL;

IF COL_LENGTH(N'dbo.GroupMembers', N'ExpiresAtUtc') IS NULL
    ALTER TABLE dbo.GroupMembers ADD ExpiresAtUtc datetime NULL;

IF COL_LENGTH(N'dbo.GroupMembers', N'IsTemporary') IS NULL
    ALTER TABLE dbo.GroupMembers ADD IsTemporary bit NOT NULL
        CONSTRAINT DF_GroupMembers_IsTemporary DEFAULT (0) WITH VALUES;
ELSE IF NOT EXISTS (
    SELECT 1
    FROM sys.default_constraints dc
    INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'dbo.GroupMembers') AND c.name = N'IsTemporary'
)
    ALTER TABLE dbo.GroupMembers ADD DEFAULT (0) FOR IsTemporary;

IF COL_LENGTH(N'dbo.Tasks', N'IsGroupArrival') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1 FROM sys.default_constraints dc
       INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
       WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Tasks') AND c.name = N'IsGroupArrival'
   )
    ALTER TABLE dbo.Tasks ADD DEFAULT (0) FOR IsGroupArrival;

IF COL_LENGTH(N'dbo.Tasks', N'ArrivalNotified') IS NOT NULL
   AND NOT EXISTS (
       SELECT 1 FROM sys.default_constraints dc
       INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
       WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Tasks') AND c.name = N'ArrivalNotified'
   )
    ALTER TABLE dbo.Tasks ADD DEFAULT (0) FOR ArrivalNotified;

IF COL_LENGTH(N'dbo.TaskRequiredMembers', N'LeftLocation') IS NULL
    ALTER TABLE dbo.TaskRequiredMembers ADD LeftLocation bit NOT NULL
        CONSTRAINT DF_TaskRequiredMember_LeftLocation_Repair DEFAULT (0) WITH VALUES;
ELSE IF NOT EXISTS (
    SELECT 1
    FROM sys.default_constraints dc
    INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'dbo.TaskRequiredMembers') AND c.name = N'LeftLocation'
)
    ALTER TABLE dbo.TaskRequiredMembers ADD DEFAULT (0) FOR LeftLocation;

IF OBJECT_ID(N'dbo.GroupMembers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.GroupMembers', N'ExpiresAtUtc') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GroupMembers') AND name = N'IX_GroupMembers_ExpiresAtUtc')
    CREATE INDEX IX_GroupMembers_ExpiresAtUtc ON dbo.GroupMembers(ExpiresAtUtc) WHERE ExpiresAtUtc IS NOT NULL;

IF OBJECT_ID(N'dbo.TaskDemoTripMembers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskDemoTripMembers') AND name = N'IX_TaskDemoTripMembers_UserId')
    CREATE INDEX IX_TaskDemoTripMembers_UserId ON dbo.TaskDemoTripMembers(UserId);
""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // This reconciliation migration is intentionally non-destructive.
    }
}
