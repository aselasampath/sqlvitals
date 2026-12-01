-- What identifies a Query Store plan (#259), read before a cached plan is shown: the database (a restore
-- changes create_date), the plan's query, its hash and when it was first compiled. A plan_id handed out again
-- after QUERY_STORE CLEAR has another first compile. No row: Query Store no longer has the plan.
SELECT CONCAT(DB_ID(), N'|', CONVERT(nvarchar(30), d.create_date, 126), N'|', p.query_id, N'|',
              CONVERT(nvarchar(30), p.query_plan_hash, 1), N'|', CONVERT(nvarchar(40), p.initial_compile_start_time, 127)) AS PlanIdentity
FROM sys.query_store_plan p
CROSS JOIN sys.databases d
WHERE p.plan_id = @planId AND d.database_id = DB_ID()
