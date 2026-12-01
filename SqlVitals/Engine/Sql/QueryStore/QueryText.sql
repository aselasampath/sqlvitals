SELECT query_sql_text AS QueryText
FROM sys.query_store_query_text
WHERE query_text_id = @queryTextId
