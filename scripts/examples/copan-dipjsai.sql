-- Select the connection for Copan_novo.gdb and run this file in the SQL editor.
-- The sample is limited to keep the test independent of the full table size.
SELECT COUNT(*) AS SAMPLE_SIZE
FROM (
    SELECT FIRST 1000 d.ANO
    FROM DIPJSAI d
    WHERE d.ANO BETWEEN 2014 AND 2026
) sample_rows;

SELECT FIRST 10 d.ANO
FROM DIPJSAI d
WHERE d.ANO BETWEEN 2014 AND 2026;
