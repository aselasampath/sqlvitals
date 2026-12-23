SELECT CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(128))     AS ProductVersion,
       CAST(SERVERPROPERTY('ProductLevel') AS NVARCHAR(128))       AS ProductLevel,
       CAST(SERVERPROPERTY('ProductUpdateLevel') AS NVARCHAR(128)) AS UpdateLevel
