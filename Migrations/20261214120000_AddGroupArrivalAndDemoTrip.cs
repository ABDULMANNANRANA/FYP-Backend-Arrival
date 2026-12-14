using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TODOLISTAPI.Models;

#nullable disable

namespace TODOLISTAPI.Migrations;

[DbContext(typeof(TodoSmartAlertsContext))]
[Migration("20261214120000_AddGroupArrivalAndDemoTrip")]
public sealed class AddGroupArrivalAndDemoTrip : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
IF COL_LENGTH('dbo.Tasks','IsGroupArrival') IS NULL ALTER TABLE dbo.Tasks ADD IsGroupArrival bit NOT NULL CONSTRAINT DF_Tasks_IsGroupArrival DEFAULT(0) WITH VALUES;
IF COL_LENGTH('dbo.Tasks','GroupArrivalStatus') IS NULL ALTER TABLE dbo.Tasks ADD GroupArrivalStatus nvarchar(30) NULL;
IF COL_LENGTH('dbo.Tasks','DestinationName') IS NULL ALTER TABLE dbo.Tasks ADD DestinationName nvarchar(300) NULL;
IF COL_LENGTH('dbo.Tasks','DestinationAddress') IS NULL ALTER TABLE dbo.Tasks ADD DestinationAddress nvarchar(500) NULL;
IF COL_LENGTH('dbo.Tasks','ArrivalNotified') IS NULL ALTER TABLE dbo.Tasks ADD ArrivalNotified bit NOT NULL CONSTRAINT DF_Tasks_ArrivalNotified DEFAULT(0) WITH VALUES;
IF COL_LENGTH('dbo.Tasks','ArrivalNotifiedAt') IS NULL ALTER TABLE dbo.Tasks ADD ArrivalNotifiedAt datetime2 NULL;

IF OBJECT_ID('dbo.TaskRequiredMembers','U') IS NULL
BEGIN
 CREATE TABLE dbo.TaskRequiredMembers (
  Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_TaskRequiredMembers PRIMARY KEY,
  TaskId int NOT NULL, UserId int NOT NULL,
  HasArrived bit NOT NULL CONSTRAINT DF_TaskRequiredMembers_HasArrived DEFAULT(0),
  LeftLocation bit NOT NULL CONSTRAINT DF_TaskRequiredMembers_LeftLocation DEFAULT(0),
  ArrivedAt datetime NULL, LastLatitude decimal(9,6) NULL, LastLongitude decimal(9,6) NULL,
  LastAccuracyMeters float NULL, LastLocationAt datetime NULL, LastDistanceMeters float NULL,
  CONSTRAINT FK_TaskRequiredMembers_Task FOREIGN KEY(TaskId) REFERENCES dbo.Tasks(Id) ON DELETE CASCADE,
  CONSTRAINT FK_TaskRequiredMembers_User FOREIGN KEY(UserId) REFERENCES dbo.Users(Id)
 );
END;
IF COL_LENGTH('dbo.TaskRequiredMembers','LeftLocation') IS NULL ALTER TABLE dbo.TaskRequiredMembers ADD LeftLocation bit NOT NULL CONSTRAINT DF_TaskRequiredMembers_LeftLocation DEFAULT(0) WITH VALUES;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='UX_TaskRequiredMembers_Task_User' AND object_id=OBJECT_ID('dbo.TaskRequiredMembers')) CREATE UNIQUE INDEX UX_TaskRequiredMembers_Task_User ON dbo.TaskRequiredMembers(TaskId,UserId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_TaskRequiredMembers_Task_Arrived' AND object_id=OBJECT_ID('dbo.TaskRequiredMembers')) CREATE INDEX IX_TaskRequiredMembers_Task_Arrived ON dbo.TaskRequiredMembers(TaskId,HasArrived);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_TaskRequiredMembers_User' AND object_id=OBJECT_ID('dbo.TaskRequiredMembers')) CREATE INDEX IX_TaskRequiredMembers_User ON dbo.TaskRequiredMembers(UserId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Tasks_IsGroupArrival' AND object_id=OBJECT_ID('dbo.Tasks')) CREATE INDEX IX_Tasks_IsGroupArrival ON dbo.Tasks(IsGroupArrival,GroupArrivalStatus);

IF OBJECT_ID('dbo.TaskDemoTrips','U') IS NULL
BEGIN
 CREATE TABLE dbo.TaskDemoTrips (
  TaskId int NOT NULL CONSTRAINT PK_TaskDemoTrips PRIMARY KEY,
  IsRunning bit NOT NULL CONSTRAINT DF_TaskDemoTrips_IsRunning DEFAULT(0),
  ArrivalNotified bit NOT NULL CONSTRAINT DF_TaskDemoTrips_ArrivalNotified DEFAULT(0),
  StartedAt datetime2 NOT NULL, CompletedAt datetime2 NULL,
  CONSTRAINT FK_TaskDemoTrips_Task FOREIGN KEY(TaskId) REFERENCES dbo.Tasks(Id) ON DELETE CASCADE
 );
END;
IF OBJECT_ID('dbo.TaskDemoTripMembers','U') IS NULL
BEGIN
 CREATE TABLE dbo.TaskDemoTripMembers (
  Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_TaskDemoTripMembers PRIMARY KEY,
  TaskId int NOT NULL, UserId int NOT NULL,
  Latitude decimal(10,7) NOT NULL, Longitude decimal(10,7) NOT NULL,
  DistanceMeters float NOT NULL, HasArrived bit NOT NULL, ArrivedAt datetime2 NULL, UpdatedAt datetime2 NOT NULL,
  CONSTRAINT FK_TaskDemoTripMembers_Trip FOREIGN KEY(TaskId) REFERENCES dbo.TaskDemoTrips(TaskId) ON DELETE CASCADE,
  CONSTRAINT FK_TaskDemoTripMembers_User FOREIGN KEY(UserId) REFERENCES dbo.Users(Id)
 );
 CREATE UNIQUE INDEX UX_TaskDemoTripMembers_Task_User ON dbo.TaskDemoTripMembers(TaskId,UserId);
END;
""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("IF OBJECT_ID('dbo.TaskDemoTripMembers','U') IS NOT NULL DROP TABLE dbo.TaskDemoTripMembers; IF OBJECT_ID('dbo.TaskDemoTrips','U') IS NOT NULL DROP TABLE dbo.TaskDemoTrips;");
    }
}
