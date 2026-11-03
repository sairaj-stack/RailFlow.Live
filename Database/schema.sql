/* Run with sqlcmd or SSMS. Development seed only; adapt operators and fares for your own services. */
IF DB_ID(N'RailFlow') IS NULL CREATE DATABASE RailFlow;
GO
USE RailFlow;
GO
IF OBJECT_ID(N'dbo.Users', N'U') IS NULL
CREATE TABLE dbo.Users (
 Id UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Users PRIMARY KEY DEFAULT NEWID(),
 Email NVARCHAR(254) NOT NULL, FullName NVARCHAR(120) NOT NULL,
 PasswordHash NVARCHAR(1000) NOT NULL,
 CreatedUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_Users_Email UNIQUE(Email)
);
GO
IF OBJECT_ID(N'dbo.Stations', N'U') IS NULL
CREATE TABLE dbo.Stations (Id INT NOT NULL PRIMARY KEY, Code VARCHAR(8) NOT NULL UNIQUE, Name NVARCHAR(100) NOT NULL, City NVARCHAR(100) NOT NULL);
GO
IF OBJECT_ID(N'dbo.Services', N'U') IS NULL
CREATE TABLE dbo.Services (Id INT NOT NULL PRIMARY KEY, Number VARCHAR(12) NOT NULL UNIQUE, Name NVARCHAR(120) NOT NULL);
GO
IF OBJECT_ID(N'dbo.ServiceStops', N'U') IS NULL
CREATE TABLE dbo.ServiceStops (
 ServiceId INT NOT NULL REFERENCES dbo.Services(Id), StopOrder INT NOT NULL,
 StationId INT NOT NULL REFERENCES dbo.Stations(Id), ArrivalTime TIME(0) NULL, DepartureTime TIME(0) NULL,
 CONSTRAINT PK_ServiceStops PRIMARY KEY(ServiceId, StopOrder),
 CONSTRAINT UQ_ServiceStops_Station UNIQUE(ServiceId,StationId)
);
GO
IF OBJECT_ID(N'dbo.ServiceClasses', N'U') IS NULL
CREATE TABLE dbo.ServiceClasses (
 ServiceId INT NOT NULL REFERENCES dbo.Services(Id), ClassCode VARCHAR(8) NOT NULL,
 FarePerSegment DECIMAL(12,2) NOT NULL CHECK(FarePerSegment > 0),
 CONSTRAINT PK_ServiceClasses PRIMARY KEY(ServiceId,ClassCode)
);
GO
IF OBJECT_ID(N'dbo.Seats', N'U') IS NULL
CREATE TABLE dbo.Seats (
 Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY, ServiceId INT NOT NULL REFERENCES dbo.Services(Id),
 ClassCode VARCHAR(8) NOT NULL, Coach VARCHAR(10) NOT NULL, SeatNumber INT NOT NULL,
 CONSTRAINT FK_Seats_Class FOREIGN KEY(ServiceId, ClassCode) REFERENCES dbo.ServiceClasses(ServiceId,ClassCode),
 CONSTRAINT UQ_Seats_ServiceClassCoachNumber UNIQUE(ServiceId,ClassCode,Coach,SeatNumber)
);
GO
IF OBJECT_ID(N'dbo.Bookings', N'U') IS NULL
CREATE TABLE dbo.Bookings (
 Id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, UserId UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Users(Id),
 IdempotencyKey UNIQUEIDENTIFIER NOT NULL, Reference VARCHAR(24) NOT NULL UNIQUE,
 ServiceId INT NOT NULL REFERENCES dbo.Services(Id), TravelDate DATE NOT NULL,
 FromStop INT NOT NULL, ToStop INT NOT NULL, ClassCode VARCHAR(8) NOT NULL,
 Status VARCHAR(16) NOT NULL CHECK(Status IN ('Held','Confirmed','Expired','Cancelled')),
 Total DECIMAL(12,2) NOT NULL CHECK(Total >= 0), HoldExpiresUtc DATETIME2(3) NULL,
 CreatedUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ConfirmedUtc DATETIME2(3) NULL,
 CONSTRAINT CK_Bookings_StopOrder CHECK(ToStop > FromStop),
 CONSTRAINT UQ_Bookings_UserIdempotency UNIQUE(UserId,IdempotencyKey)
);
GO
IF OBJECT_ID(N'dbo.Passengers', N'U') IS NULL
CREATE TABLE dbo.Passengers (
 Id BIGINT IDENTITY(1,1) PRIMARY KEY, BookingId UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Bookings(Id),
 SeatId INT NOT NULL REFERENCES dbo.Seats(Id), FullName NVARCHAR(120) NOT NULL,
 Age TINYINT NOT NULL CHECK(Age BETWEEN 1 AND 120), Gender VARCHAR(16) NOT NULL,
 CONSTRAINT UQ_Passengers_BookingSeat UNIQUE(BookingId,SeatId)
);
GO
/* Segment allocation is the source of truth; one seat may be reused on NON-overlapping journey segments. */
IF OBJECT_ID(N'dbo.SeatClaims', N'U') IS NULL
CREATE TABLE dbo.SeatClaims (
 BookingId UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Bookings(Id),
 SeatId INT NOT NULL REFERENCES dbo.Seats(Id), ServiceId INT NOT NULL,
 TravelDate DATE NOT NULL, SegmentStart INT NOT NULL, SegmentEnd INT NOT NULL,
 Status VARCHAR(12) NOT NULL CHECK(Status IN ('Held','Confirmed','Expired','Cancelled')),
 ExpiresUtc DATETIME2(3) NULL,
 CONSTRAINT PK_SeatClaims PRIMARY KEY(BookingId,SeatId),
 CONSTRAINT CK_SeatClaims_Segments CHECK(SegmentEnd > SegmentStart)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.SeatClaims') AND name='IX_SeatClaims_Lookup')
CREATE INDEX IX_SeatClaims_Lookup ON dbo.SeatClaims(ServiceId, TravelDate, SeatId, SegmentStart, SegmentEnd) INCLUDE(Status,ExpiresUtc);
GO
IF OBJECT_ID(N'dbo.Payments', N'U') IS NULL
CREATE TABLE dbo.Payments (
 Id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY, BookingId UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.Bookings(Id),
 Provider VARCHAR(32) NOT NULL, ProviderPaymentId VARCHAR(128) NULL,
 Status VARCHAR(20) NOT NULL, Amount DECIMAL(12,2) NOT NULL, CreatedUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_Payments_Booking UNIQUE(BookingId)
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Payments') AND name='UX_Payments_ProviderPayment')
CREATE UNIQUE INDEX UX_Payments_ProviderPayment ON dbo.Payments(Provider,ProviderPaymentId) WHERE ProviderPaymentId IS NOT NULL;
GO
IF OBJECT_ID(N'dbo.Outbox', N'U') IS NULL
CREATE TABLE dbo.Outbox (
 Id BIGINT IDENTITY(1,1) PRIMARY KEY, BookingId UNIQUEIDENTIFIER NOT NULL, EventType VARCHAR(64) NOT NULL,
 Payload NVARCHAR(MAX) NOT NULL, CreatedUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 ProcessedUtc DATETIME2(3) NULL, Attempts INT NOT NULL DEFAULT 0
);
GO
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.Outbox') AND name='IX_Outbox_Pending')
CREATE INDEX IX_Outbox_Pending ON dbo.Outbox(ProcessedUtc,Id) INCLUDE(Attempts);
GO
-- Development/demo timetable and synthetic train inventory (not official operator data).
IF NOT EXISTS (SELECT 1 FROM dbo.Stations)
BEGIN
 INSERT dbo.Stations(Id,Code,Name,City) VALUES
 (1,'CSMT','Mumbai CSMT','Mumbai'),(2,'TNA','Thane','Thane'),(3,'PUNE','Pune Junction','Pune'),
 (4,'SUR','Solapur','Solapur'),(5,'SC','Secunderabad','Hyderabad'),(6,'NGP','Nagpur','Nagpur'),
 (7,'BPL','Bhopal Junction','Bhopal'),(8,'NDLS','New Delhi','Delhi');
 INSERT dbo.Services(Id,Number,Name) VALUES(101,'RF12001','Deccan Connect'),(102,'RF12002','Central Express'),(103,'RF12003','Capital Link');
 INSERT dbo.ServiceStops(ServiceId,StopOrder,StationId,ArrivalTime,DepartureTime) VALUES
 (101,1,1,NULL,'06:00'),(101,2,2,'06:35','06:38'),(101,3,3,'09:20','09:30'),(101,4,4,'13:15',NULL),
 (102,1,1,NULL,'07:00'),(102,2,2,'07:40','07:45'),(102,3,6,'16:00','16:15'),(102,4,5,'23:45',NULL),
 (103,1,3,NULL,'05:45'),(103,2,4,'08:30','08:40'),(103,3,7,'19:00','19:15'),(103,4,8,'05:30',NULL);
 INSERT dbo.ServiceClasses(ServiceId,ClassCode,FarePerSegment) VALUES
 (101,'SL',240),(101,'3A',720),(101,'2A',1100),
 (102,'SL',310),(102,'3A',950),(102,'2A',1400),
 (103,'SL',420),(103,'3A',1350),(103,'2A',2200);
 DECLARE @i INT=1;
 WHILE @i<=3
 BEGIN
  DECLARE @service INT = CASE @i WHEN 1 THEN 101 WHEN 2 THEN 102 ELSE 103 END;
  DECLARE @s INT=1;
  WHILE @s<=40
  BEGIN
   INSERT dbo.Seats(ServiceId,ClassCode,Coach,SeatNumber) VALUES(@service,'SL','S1',@s);
   INSERT dbo.Seats(ServiceId,ClassCode,Coach,SeatNumber) VALUES(@service,'3A','B1',@s);
   INSERT dbo.Seats(ServiceId,ClassCode,Coach,SeatNumber) VALUES(@service,'2A','A1',@s);
   SET @s=@s+1;
  END
  SET @i=@i+1;
 END
END
GO
