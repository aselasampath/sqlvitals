-- The sessions named as SP Trace names its own (#288); TraceSessionName says which were left behind.
SELECT name AS Name
FROM /*CATALOG*/
WHERE LEFT(name, LEN(@prefix)) = @prefix
