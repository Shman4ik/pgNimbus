namespace PgNimbus.Core.Tests.QueryLab;

/// <summary>
/// Real plans from PostgreSQL 19.0 (<c>postgres:19</c>), the same statement and data as
/// <see cref="RealPlans"/> (400,000 orders, 10,000 customers), captured with
/// <c>EXPLAIN (ANALYZE, BUFFERS, SETTINGS, WAL, IO)</c>. 19 adds the IO option (per-node
/// prefetch and I/O request figures), "WAL FPI Bytes" and "WAL Buffers Full" under WAL, and
/// Memoize's estimates. The Memoize plan is
/// <code>
/// SET enable_hashjoin = off; SET enable_mergejoin = off; SET max_parallel_workers_per_gather = 0;
/// SELECT c.region, count(*) FROM orders o JOIN customers c ON c.id = o.customer_id
/// WHERE o.placed_at &lt; '2026-01-03' GROUP BY c.region
/// </code>
/// with an index on <c>orders.placed_at</c>. The text forms are psql's output, framing included.
/// </summary>
public static class RealPlans19
{
    /// <summary>The before plan in FORMAT JSON, cold: orders evicted from shared buffers first, so its scan reports I/O.</summary>
    public const string BeforeJson = """
        [
          {
            "Plan": {
              "Node Type": "Aggregate",
              "Strategy": "Sorted",
              "Partial Mode": "Finalize",
              "Parallel Aware": false,
              "Async Capable": false,
              "Startup Cost": 6892.34,
              "Total Cost": 6892.85,
              "Plan Rows": 1,
              "Plan Width": 53,
              "Actual Startup Time": 16.917,
              "Actual Total Time": 19.218,
              "Actual Rows": 1.00,
              "Actual Loops": 1,
              "Disabled": false,
              "Group Key": ["c.name"],
              "Shared Hit Blocks": 15,
              "Shared Read Blocks": 2942,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0,
              "WAL Records": 0,
              "WAL FPI": 0,
              "WAL Bytes": 0,
              "WAL FPI Bytes": 0,
              "WAL Buffers Full": 0,
              "Plans": [
                {
                  "Node Type": "Gather Merge",
                  "Parent Relationship": "Outer",
                  "Parallel Aware": false,
                  "Async Capable": false,
                  "Startup Cost": 6892.34,
                  "Total Cost": 6892.82,
                  "Plan Rows": 2,
                  "Plan Width": 53,
                  "Actual Startup Time": 16.908,
                  "Actual Total Time": 19.209,
                  "Actual Rows": 2.00,
                  "Actual Loops": 1,
                  "Disabled": false,
                  "Workers Planned": 1,
                  "Workers Launched": 1,
                  "Shared Hit Blocks": 15,
                  "Shared Read Blocks": 2942,
                  "Shared Dirtied Blocks": 0,
                  "Shared Written Blocks": 0,
                  "Local Hit Blocks": 0,
                  "Local Read Blocks": 0,
                  "Local Dirtied Blocks": 0,
                  "Local Written Blocks": 0,
                  "Temp Read Blocks": 0,
                  "Temp Written Blocks": 0,
                  "WAL Records": 0,
                  "WAL FPI": 0,
                  "WAL Bytes": 0,
                  "WAL FPI Bytes": 0,
                  "WAL Buffers Full": 0,
                  "Plans": [
                    {
                      "Node Type": "Aggregate",
                      "Strategy": "Sorted",
                      "Partial Mode": "Partial",
                      "Parent Relationship": "Outer",
                      "Parallel Aware": false,
                      "Async Capable": false,
                      "Startup Cost": 5892.33,
                      "Total Cost": 5892.58,
                      "Plan Rows": 1,
                      "Plan Width": 53,
                      "Actual Startup Time": 14.001,
                      "Actual Total Time": 14.002,
                      "Actual Rows": 1.00,
                      "Actual Loops": 2,
                      "Disabled": false,
                      "Group Key": ["c.name"],
                      "Shared Hit Blocks": 15,
                      "Shared Read Blocks": 2942,
                      "Shared Dirtied Blocks": 0,
                      "Shared Written Blocks": 0,
                      "Local Hit Blocks": 0,
                      "Local Read Blocks": 0,
                      "Local Dirtied Blocks": 0,
                      "Local Written Blocks": 0,
                      "Temp Read Blocks": 0,
                      "Temp Written Blocks": 0,
                      "WAL Records": 0,
                      "WAL FPI": 0,
                      "WAL Bytes": 0,
                      "WAL FPI Bytes": 0,
                      "WAL Buffers Full": 0,
                      "Workers": [
                      ],
                      "Plans": [
                        {
                          "Node Type": "Sort",
                          "Parent Relationship": "Outer",
                          "Parallel Aware": false,
                          "Async Capable": false,
                          "Startup Cost": 5892.33,
                          "Total Cost": 5892.39,
                          "Plan Rows": 24,
                          "Plan Width": 19,
                          "Actual Startup Time": 13.987,
                          "Actual Total Time": 13.988,
                          "Actual Rows": 20.00,
                          "Actual Loops": 2,
                          "Disabled": false,
                          "Sort Key": ["c.name"],
                          "Sort Method": "quicksort",
                          "Sort Space Used": 25,
                          "Sort Space Type": "Memory",
                          "Shared Hit Blocks": 15,
                          "Shared Read Blocks": 2942,
                          "Shared Dirtied Blocks": 0,
                          "Shared Written Blocks": 0,
                          "Local Hit Blocks": 0,
                          "Local Read Blocks": 0,
                          "Local Dirtied Blocks": 0,
                          "Local Written Blocks": 0,
                          "Temp Read Blocks": 0,
                          "Temp Written Blocks": 0,
                          "WAL Records": 0,
                          "WAL FPI": 0,
                          "WAL Bytes": 0,
                          "WAL FPI Bytes": 0,
                          "WAL Buffers Full": 0,
                          "Workers": [
                            {
                              "Worker Number": 0,
                              "Sort Method": "quicksort",
                              "Sort Space Used": 25,
                              "Sort Space Type": "Memory"
                            }
                          ],
                          "Plans": [
                            {
                              "Node Type": "Nested Loop",
                              "Parent Relationship": "Outer",
                              "Parallel Aware": false,
                              "Async Capable": false,
                              "Join Type": "Inner",
                              "Startup Cost": 0.29,
                              "Total Cost": 5891.78,
                              "Plan Rows": 24,
                              "Plan Width": 19,
                              "Actual Startup Time": 1.104,
                              "Actual Total Time": 13.933,
                              "Actual Rows": 20.00,
                              "Actual Loops": 2,
                              "Disabled": false,
                              "Inner Unique": false,
                              "Shared Hit Blocks": 7,
                              "Shared Read Blocks": 2942,
                              "Shared Dirtied Blocks": 0,
                              "Shared Written Blocks": 0,
                              "Local Hit Blocks": 0,
                              "Local Read Blocks": 0,
                              "Local Dirtied Blocks": 0,
                              "Local Written Blocks": 0,
                              "Temp Read Blocks": 0,
                              "Temp Written Blocks": 0,
                              "WAL Records": 0,
                              "WAL FPI": 0,
                              "WAL Bytes": 0,
                              "WAL FPI Bytes": 0,
                              "WAL Buffers Full": 0,
                              "Workers": [
                              ],
                              "Plans": [
                                {
                                  "Node Type": "Seq Scan",
                                  "Parent Relationship": "Outer",
                                  "Parallel Aware": true,
                                  "Async Capable": false,
                                  "Relation Name": "orders",
                                  "Alias": "o",
                                  "Startup Cost": 0.00,
                                  "Total Cost": 5883.18,
                                  "Plan Rows": 24,
                                  "Plan Width": 10,
                                  "Actual Startup Time": 1.078,
                                  "Actual Total Time": 13.883,
                                  "Actual Rows": 20.00,
                                  "Actual Loops": 2,
                                  "Disabled": false,
                                  "Filter": "(customer_id = 42)",
                                  "Rows Removed by Filter": 199980,
                                  "Average Prefetch Distance": 67.034,
                                  "Max Prefetch Distance": 90,
                                  "Prefetch Capacity": 94,
                                  "I/O Count": 576,
                                  "I/O Waits": 19,
                                  "Average I/O Size": 5.108,
                                  "Average I/Os In Progress": 12.894,
                                  "Shared Hit Blocks": 0,
                                  "Shared Read Blocks": 2942,
                                  "Shared Dirtied Blocks": 0,
                                  "Shared Written Blocks": 0,
                                  "Local Hit Blocks": 0,
                                  "Local Read Blocks": 0,
                                  "Local Dirtied Blocks": 0,
                                  "Local Written Blocks": 0,
                                  "Temp Read Blocks": 0,
                                  "Temp Written Blocks": 0,
                                  "WAL Records": 0,
                                  "WAL FPI": 0,
                                  "WAL Bytes": 0,
                                  "WAL FPI Bytes": 0,
                                  "WAL Buffers Full": 0,
                                  "Workers": [
                                    {
                                      "Worker Number": 0,
                                      "Average Prefetch Distance": 63.394,
                                      "Max Prefetch Distance": 90,
                                      "Prefetch Capacity": 94,
                                      "I/O Count": 273,
                                      "I/O Waits": 8,
                                      "Average I/O Size": 4.747,
                                      "Average I/Os In Progress": 12.385
                                    }
                                  ]
                                },
                                {
                                  "Node Type": "Materialize",
                                  "Parent Relationship": "Inner",
                                  "Parallel Aware": false,
                                  "Async Capable": false,
                                  "Startup Cost": 0.29,
                                  "Total Cost": 8.31,
                                  "Plan Rows": 1,
                                  "Plan Width": 17,
                                  "Actual Startup Time": 0.001,
                                  "Actual Total Time": 0.001,
                                  "Actual Rows": 1.00,
                                  "Actual Loops": 40,
                                  "Disabled": false,
                                  "Storage": "Memory",
                                  "Maximum Storage": 17,
                                  "Shared Hit Blocks": 7,
                                  "Shared Read Blocks": 0,
                                  "Shared Dirtied Blocks": 0,
                                  "Shared Written Blocks": 0,
                                  "Local Hit Blocks": 0,
                                  "Local Read Blocks": 0,
                                  "Local Dirtied Blocks": 0,
                                  "Local Written Blocks": 0,
                                  "Temp Read Blocks": 0,
                                  "Temp Written Blocks": 0,
                                  "WAL Records": 0,
                                  "WAL FPI": 0,
                                  "WAL Bytes": 0,
                                  "WAL FPI Bytes": 0,
                                  "WAL Buffers Full": 0,
                                  "Workers": [
                                  ],
                                  "Plans": [
                                    {
                                      "Node Type": "Index Scan",
                                      "Parent Relationship": "Outer",
                                      "Parallel Aware": false,
                                      "Async Capable": false,
                                      "Scan Direction": "Forward",
                                      "Index Name": "customers_pkey",
                                      "Relation Name": "customers",
                                      "Alias": "c",
                                      "Startup Cost": 0.29,
                                      "Total Cost": 8.30,
                                      "Plan Rows": 1,
                                      "Plan Width": 17,
                                      "Actual Startup Time": 0.018,
                                      "Actual Total Time": 0.018,
                                      "Actual Rows": 1.00,
                                      "Actual Loops": 2,
                                      "Disabled": false,
                                      "Index Cond": "(id = 42)",
                                      "Rows Removed by Index Recheck": 0,
                                      "Index Searches": 2,
                                      "Shared Hit Blocks": 7,
                                      "Shared Read Blocks": 0,
                                      "Shared Dirtied Blocks": 0,
                                      "Shared Written Blocks": 0,
                                      "Local Hit Blocks": 0,
                                      "Local Read Blocks": 0,
                                      "Local Dirtied Blocks": 0,
                                      "Local Written Blocks": 0,
                                      "Temp Read Blocks": 0,
                                      "Temp Written Blocks": 0,
                                      "WAL Records": 0,
                                      "WAL FPI": 0,
                                      "WAL Bytes": 0,
                                      "WAL FPI Bytes": 0,
                                      "WAL Buffers Full": 0,
                                      "Workers": [
                                      ]
                                    }
                                  ]
                                }
                              ]
                            }
                          ]
                        }
                      ]
                    }
                  ]
                }
              ]
            },
            "Settings": {
            },
            "Planning": {
              "Shared Hit Blocks": 230,
              "Shared Read Blocks": 0,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0
            },
            "Planning Time": 0.569,
            "Triggers": [
            ],
            "Execution Time": 19.291
          }
        ]
        """;

    /// <summary>The before plan as psql prints FORMAT TEXT, cold like <see cref="BeforeJson"/>: <c>Prefetch:</c> and <c>I/O:</c> lines, a worker's indented under its own.</summary>
    public const string BeforeText = """
                                                                                     QUERY PLAN                                                                             
        --------------------------------------------------------------------------------------------------------------------------------------------------------------------
         Finalize GroupAggregate  (cost=6892.34..6892.85 rows=1 width=53) (actual time=16.612..19.931 rows=1.00 loops=1)
           Group Key: c.name
           Buffers: shared hit=15 read=2942
           ->  Gather Merge  (cost=6892.34..6892.82 rows=2 width=53) (actual time=16.606..19.925 rows=2.00 loops=1)
                 Workers Planned: 1
                 Workers Launched: 1
                 Buffers: shared hit=15 read=2942
                 ->  Partial GroupAggregate  (cost=5892.33..5892.58 rows=1 width=53) (actual time=14.610..14.611 rows=1.00 loops=2)
                       Group Key: c.name
                       Buffers: shared hit=15 read=2942
                       ->  Sort  (cost=5892.33..5892.39 rows=24 width=19) (actual time=14.598..14.600 rows=20.00 loops=2)
                             Sort Key: c.name
                             Sort Method: quicksort  Memory: 25kB
                             Buffers: shared hit=15 read=2942
                             Worker 0:  Sort Method: quicksort  Memory: 25kB
                             ->  Nested Loop  (cost=0.29..5891.78 rows=24 width=19) (actual time=1.021..14.543 rows=20.00 loops=2)
                                   Buffers: shared hit=7 read=2942
                                   ->  Parallel Seq Scan on orders o  (cost=0.00..5883.18 rows=24 width=10) (actual time=0.995..14.470 rows=20.00 loops=2)
                                         Filter: (customer_id = 42)
                                         Rows Removed by Filter: 199980
                                         Prefetch: avg=50.60 max=64 capacity=94
                                         I/O: count=718 waits=12 size=4.10 in-progress=13.01
                                         Buffers: shared read=2942
                                         Worker 0:  Prefetch: avg=51.02 max=64 capacity=94
                                           I/O: count=345 waits=6 size=3.92 in-progress=12.86
                                   ->  Materialize  (cost=0.29..8.31 rows=1 width=17) (actual time=0.002..0.002 rows=1.00 loops=40)
                                         Storage: Memory  Maximum Storage: 17kB
                                         Buffers: shared hit=7
                                         ->  Index Scan using customers_pkey on customers c  (cost=0.29..8.30 rows=1 width=17) (actual time=0.017..0.018 rows=1.00 loops=2)
                                               Index Cond: (id = 42)
                                               Index Searches: 2
                                               Buffers: shared hit=7
         Planning Time: 0.141 ms
         Execution Time: 19.977 ms
        (34 rows)
        """;

    /// <summary>The after plan (with <c>orders_customer_id_idx</c>) in FORMAT JSON, warm.</summary>
    public const string AfterJson = """
        [
          {
            "Plan": {
              "Node Type": "Aggregate",
              "Strategy": "Sorted",
              "Partial Mode": "Simple",
              "Parallel Aware": false,
              "Async Capable": false,
              "Startup Cost": 161.01,
              "Total Cost": 161.42,
              "Plan Rows": 1,
              "Plan Width": 53,
              "Actual Startup Time": 0.040,
              "Actual Total Time": 0.040,
              "Actual Rows": 1.00,
              "Actual Loops": 1,
              "Disabled": false,
              "Group Key": ["c.name"],
              "Shared Hit Blocks": 46,
              "Shared Read Blocks": 0,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0,
              "WAL Records": 0,
              "WAL FPI": 0,
              "WAL Bytes": 0,
              "WAL FPI Bytes": 0,
              "WAL Buffers Full": 0,
              "Plans": [
                {
                  "Node Type": "Sort",
                  "Parent Relationship": "Outer",
                  "Parallel Aware": false,
                  "Async Capable": false,
                  "Startup Cost": 161.01,
                  "Total Cost": 161.11,
                  "Plan Rows": 40,
                  "Plan Width": 19,
                  "Actual Startup Time": 0.032,
                  "Actual Total Time": 0.033,
                  "Actual Rows": 40.00,
                  "Actual Loops": 1,
                  "Disabled": false,
                  "Sort Key": ["c.name"],
                  "Sort Method": "quicksort",
                  "Sort Space Used": 26,
                  "Sort Space Type": "Memory",
                  "Shared Hit Blocks": 46,
                  "Shared Read Blocks": 0,
                  "Shared Dirtied Blocks": 0,
                  "Shared Written Blocks": 0,
                  "Local Hit Blocks": 0,
                  "Local Read Blocks": 0,
                  "Local Dirtied Blocks": 0,
                  "Local Written Blocks": 0,
                  "Temp Read Blocks": 0,
                  "Temp Written Blocks": 0,
                  "WAL Records": 0,
                  "WAL FPI": 0,
                  "WAL Bytes": 0,
                  "WAL FPI Bytes": 0,
                  "WAL Buffers Full": 0,
                  "Plans": [
                    {
                      "Node Type": "Nested Loop",
                      "Parent Relationship": "Outer",
                      "Parallel Aware": false,
                      "Async Capable": false,
                      "Join Type": "Inner",
                      "Startup Cost": 5.02,
                      "Total Cost": 159.94,
                      "Plan Rows": 40,
                      "Plan Width": 19,
                      "Actual Startup Time": 0.013,
                      "Actual Total Time": 0.027,
                      "Actual Rows": 40.00,
                      "Actual Loops": 1,
                      "Disabled": false,
                      "Inner Unique": false,
                      "Shared Hit Blocks": 46,
                      "Shared Read Blocks": 0,
                      "Shared Dirtied Blocks": 0,
                      "Shared Written Blocks": 0,
                      "Local Hit Blocks": 0,
                      "Local Read Blocks": 0,
                      "Local Dirtied Blocks": 0,
                      "Local Written Blocks": 0,
                      "Temp Read Blocks": 0,
                      "Temp Written Blocks": 0,
                      "WAL Records": 0,
                      "WAL FPI": 0,
                      "WAL Bytes": 0,
                      "WAL FPI Bytes": 0,
                      "WAL Buffers Full": 0,
                      "Plans": [
                        {
                          "Node Type": "Index Scan",
                          "Parent Relationship": "Outer",
                          "Parallel Aware": false,
                          "Async Capable": false,
                          "Scan Direction": "Forward",
                          "Index Name": "customers_pkey",
                          "Relation Name": "customers",
                          "Alias": "c",
                          "Startup Cost": 0.29,
                          "Total Cost": 8.30,
                          "Plan Rows": 1,
                          "Plan Width": 17,
                          "Actual Startup Time": 0.004,
                          "Actual Total Time": 0.004,
                          "Actual Rows": 1.00,
                          "Actual Loops": 1,
                          "Disabled": false,
                          "Index Cond": "(id = 42)",
                          "Rows Removed by Index Recheck": 0,
                          "Index Searches": 1,
                          "Shared Hit Blocks": 3,
                          "Shared Read Blocks": 0,
                          "Shared Dirtied Blocks": 0,
                          "Shared Written Blocks": 0,
                          "Local Hit Blocks": 0,
                          "Local Read Blocks": 0,
                          "Local Dirtied Blocks": 0,
                          "Local Written Blocks": 0,
                          "Temp Read Blocks": 0,
                          "Temp Written Blocks": 0,
                          "WAL Records": 0,
                          "WAL FPI": 0,
                          "WAL Bytes": 0,
                          "WAL FPI Bytes": 0,
                          "WAL Buffers Full": 0
                        },
                        {
                          "Node Type": "Bitmap Heap Scan",
                          "Parent Relationship": "Inner",
                          "Parallel Aware": false,
                          "Async Capable": false,
                          "Relation Name": "orders",
                          "Alias": "o",
                          "Startup Cost": 4.73,
                          "Total Cost": 151.24,
                          "Plan Rows": 40,
                          "Plan Width": 10,
                          "Actual Startup Time": 0.008,
                          "Actual Total Time": 0.020,
                          "Actual Rows": 40.00,
                          "Actual Loops": 1,
                          "Disabled": false,
                          "Recheck Cond": "(customer_id = 42)",
                          "Rows Removed by Index Recheck": 0,
                          "Exact Heap Blocks": 40,
                          "Lossy Heap Blocks": 0,
                          "Average Prefetch Distance": 1.000,
                          "Max Prefetch Distance": 1,
                          "Prefetch Capacity": 94,
                          "I/O Count": 0,
                          "I/O Waits": 0,
                          "Average I/O Size": 0.000,
                          "Average I/Os In Progress": 0.000,
                          "Shared Hit Blocks": 43,
                          "Shared Read Blocks": 0,
                          "Shared Dirtied Blocks": 0,
                          "Shared Written Blocks": 0,
                          "Local Hit Blocks": 0,
                          "Local Read Blocks": 0,
                          "Local Dirtied Blocks": 0,
                          "Local Written Blocks": 0,
                          "Temp Read Blocks": 0,
                          "Temp Written Blocks": 0,
                          "WAL Records": 0,
                          "WAL FPI": 0,
                          "WAL Bytes": 0,
                          "WAL FPI Bytes": 0,
                          "WAL Buffers Full": 0,
                          "Plans": [
                            {
                              "Node Type": "Bitmap Index Scan",
                              "Parent Relationship": "Outer",
                              "Parallel Aware": false,
                              "Async Capable": false,
                              "Index Name": "orders_customer_id_idx",
                              "Startup Cost": 0.00,
                              "Total Cost": 4.72,
                              "Plan Rows": 40,
                              "Plan Width": 0,
                              "Actual Startup Time": 0.003,
                              "Actual Total Time": 0.003,
                              "Actual Rows": 40.00,
                              "Actual Loops": 1,
                              "Disabled": false,
                              "Index Cond": "(customer_id = 42)",
                              "Index Searches": 1,
                              "Shared Hit Blocks": 3,
                              "Shared Read Blocks": 0,
                              "Shared Dirtied Blocks": 0,
                              "Shared Written Blocks": 0,
                              "Local Hit Blocks": 0,
                              "Local Read Blocks": 0,
                              "Local Dirtied Blocks": 0,
                              "Local Written Blocks": 0,
                              "Temp Read Blocks": 0,
                              "Temp Written Blocks": 0,
                              "WAL Records": 0,
                              "WAL FPI": 0,
                              "WAL Bytes": 0,
                              "WAL FPI Bytes": 0,
                              "WAL Buffers Full": 0
                            }
                          ]
                        }
                      ]
                    }
                  ]
                }
              ]
            },
            "Settings": {
            },
            "Planning": {
              "Shared Hit Blocks": 0,
              "Shared Read Blocks": 0,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0
            },
            "Planning Time": 0.055,
            "Triggers": [
            ],
            "Execution Time": 0.054
          }
        ]
        """;

    /// <summary>The after plan as psql prints FORMAT TEXT.</summary>
    public const string AfterText = """
                                                                              QUERY PLAN                                                                      
        ------------------------------------------------------------------------------------------------------------------------------------------------------
         GroupAggregate  (cost=161.01..161.42 rows=1 width=53) (actual time=0.038..0.039 rows=1.00 loops=1)
           Group Key: c.name
           Buffers: shared hit=46
           ->  Sort  (cost=161.01..161.11 rows=40 width=19) (actual time=0.030..0.032 rows=40.00 loops=1)
                 Sort Key: c.name
                 Sort Method: quicksort  Memory: 26kB
                 Buffers: shared hit=46
                 ->  Nested Loop  (cost=5.02..159.94 rows=40 width=19) (actual time=0.012..0.026 rows=40.00 loops=1)
                       Buffers: shared hit=46
                       ->  Index Scan using customers_pkey on customers c  (cost=0.29..8.30 rows=1 width=17) (actual time=0.004..0.004 rows=1.00 loops=1)
                             Index Cond: (id = 42)
                             Index Searches: 1
                             Buffers: shared hit=3
                       ->  Bitmap Heap Scan on orders o  (cost=4.73..151.24 rows=40 width=10) (actual time=0.007..0.019 rows=40.00 loops=1)
                             Recheck Cond: (customer_id = 42)
                             Heap Blocks: exact=40
                             Prefetch: avg=1.00 max=1 capacity=94
                             Buffers: shared hit=43
                             ->  Bitmap Index Scan on orders_customer_id_idx  (cost=0.00..4.72 rows=40 width=0) (actual time=0.003..0.003 rows=40.00 loops=1)
                                   Index Cond: (customer_id = 42)
                                   Index Searches: 1
                                   Buffers: shared hit=3
         Planning Time: 0.051 ms
         Execution Time: 0.051 ms
        (24 rows)
        """;

    /// <summary>A Nested Loop over a Memoize, FORMAT JSON: PostgreSQL 19 adds the planner's estimates ("Estimated Capacity", "Estimated Hit Percent", …).</summary>
    public const string MemoizeJson = """
        [
          {
            "Plan": {
              "Node Type": "Aggregate",
              "Strategy": "Hashed",
              "Partial Mode": "Simple",
              "Parallel Aware": false,
              "Async Capable": false,
              "Startup Cost": 4164.62,
              "Total Cost": 4164.66,
              "Plan Rows": 4,
              "Plan Width": 13,
              "Actual Startup Time": 3.366,
              "Actual Total Time": 3.367,
              "Actual Rows": 2.00,
              "Actual Loops": 1,
              "Disabled": false,
              "Group Key": ["c.region"],
              "Planned Partitions": 0,
              "HashAgg Batches": 1,
              "Peak Memory Usage": 32,
              "Disk Usage": 0,
              "Shared Hit Blocks": 1976,
              "Shared Read Blocks": 2,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0,
              "Plans": [
                {
                  "Node Type": "Nested Loop",
                  "Parent Relationship": "Outer",
                  "Parallel Aware": false,
                  "Async Capable": false,
                  "Join Type": "Inner",
                  "Startup Cost": 33.14,
                  "Total Cost": 4151.45,
                  "Plan Rows": 2635,
                  "Plan Width": 5,
                  "Actual Startup Time": 0.318,
                  "Actual Total Time": 2.965,
                  "Actual Rows": 2667.00,
                  "Actual Loops": 1,
                  "Disabled": false,
                  "Inner Unique": true,
                  "Shared Hit Blocks": 1976,
                  "Shared Read Blocks": 2,
                  "Shared Dirtied Blocks": 0,
                  "Shared Written Blocks": 0,
                  "Local Hit Blocks": 0,
                  "Local Read Blocks": 0,
                  "Local Dirtied Blocks": 0,
                  "Local Written Blocks": 0,
                  "Temp Read Blocks": 0,
                  "Temp Written Blocks": 0,
                  "Plans": [
                    {
                      "Node Type": "Bitmap Heap Scan",
                      "Parent Relationship": "Outer",
                      "Parallel Aware": false,
                      "Async Capable": false,
                      "Relation Name": "orders",
                      "Alias": "o",
                      "Startup Cost": 32.84,
                      "Total Cost": 3051.34,
                      "Plan Rows": 2635,
                      "Plan Width": 4,
                      "Actual Startup Time": 0.295,
                      "Actual Total Time": 1.747,
                      "Actual Rows": 2667.00,
                      "Actual Loops": 1,
                      "Disabled": false,
                      "Recheck Cond": "(placed_at < '2026-01-03 00:00:00+00'::timestamp with time zone)",
                      "Rows Removed by Index Recheck": 0,
                      "Exact Heap Blocks": 1373,
                      "Lossy Heap Blocks": 0,
                      "Shared Hit Blocks": 1376,
                      "Shared Read Blocks": 2,
                      "Shared Dirtied Blocks": 0,
                      "Shared Written Blocks": 0,
                      "Local Hit Blocks": 0,
                      "Local Read Blocks": 0,
                      "Local Dirtied Blocks": 0,
                      "Local Written Blocks": 0,
                      "Temp Read Blocks": 0,
                      "Temp Written Blocks": 0,
                      "Plans": [
                        {
                          "Node Type": "Bitmap Index Scan",
                          "Parent Relationship": "Outer",
                          "Parallel Aware": false,
                          "Async Capable": false,
                          "Index Name": "orders_placed_at_idx",
                          "Startup Cost": 0.00,
                          "Total Cost": 32.19,
                          "Plan Rows": 2635,
                          "Plan Width": 0,
                          "Actual Startup Time": 0.158,
                          "Actual Total Time": 0.158,
                          "Actual Rows": 2667.00,
                          "Actual Loops": 1,
                          "Disabled": false,
                          "Index Cond": "(placed_at < '2026-01-03 00:00:00+00'::timestamp with time zone)",
                          "Index Searches": 1,
                          "Shared Hit Blocks": 3,
                          "Shared Read Blocks": 2,
                          "Shared Dirtied Blocks": 0,
                          "Shared Written Blocks": 0,
                          "Local Hit Blocks": 0,
                          "Local Read Blocks": 0,
                          "Local Dirtied Blocks": 0,
                          "Local Written Blocks": 0,
                          "Temp Read Blocks": 0,
                          "Temp Written Blocks": 0
                        }
                      ]
                    },
                    {
                      "Node Type": "Memoize",
                      "Parent Relationship": "Inner",
                      "Parallel Aware": false,
                      "Async Capable": false,
                      "Startup Cost": 0.30,
                      "Total Cost": 0.46,
                      "Plan Rows": 1,
                      "Plan Width": 9,
                      "Actual Startup Time": 0.000,
                      "Actual Total Time": 0.000,
                      "Actual Rows": 1.00,
                      "Actual Loops": 2667,
                      "Disabled": false,
                      "Cache Key": "o.customer_id",
                      "Cache Mode": "logical",
                      "Estimated Capacity": 2323,
                      "Estimated Distinct Lookup Keys": 2323,
                      "Estimated Lookups": 2635,
                      "Estimated Hit Percent": 11.84,
                      "Cache Hits": 2467,
                      "Cache Misses": 200,
                      "Cache Evictions": 0,
                      "Cache Overflows": 0,
                      "Peak Memory Usage": 22,
                      "Shared Hit Blocks": 600,
                      "Shared Read Blocks": 0,
                      "Shared Dirtied Blocks": 0,
                      "Shared Written Blocks": 0,
                      "Local Hit Blocks": 0,
                      "Local Read Blocks": 0,
                      "Local Dirtied Blocks": 0,
                      "Local Written Blocks": 0,
                      "Temp Read Blocks": 0,
                      "Temp Written Blocks": 0,
                      "Plans": [
                        {
                          "Node Type": "Index Scan",
                          "Parent Relationship": "Outer",
                          "Parallel Aware": false,
                          "Async Capable": false,
                          "Scan Direction": "Forward",
                          "Index Name": "customers_pkey",
                          "Relation Name": "customers",
                          "Alias": "c",
                          "Startup Cost": 0.29,
                          "Total Cost": 0.45,
                          "Plan Rows": 1,
                          "Plan Width": 9,
                          "Actual Startup Time": 0.002,
                          "Actual Total Time": 0.002,
                          "Actual Rows": 1.00,
                          "Actual Loops": 200,
                          "Disabled": false,
                          "Index Cond": "(id = o.customer_id)",
                          "Rows Removed by Index Recheck": 0,
                          "Index Searches": 200,
                          "Shared Hit Blocks": 600,
                          "Shared Read Blocks": 0,
                          "Shared Dirtied Blocks": 0,
                          "Shared Written Blocks": 0,
                          "Local Hit Blocks": 0,
                          "Local Read Blocks": 0,
                          "Local Dirtied Blocks": 0,
                          "Local Written Blocks": 0,
                          "Temp Read Blocks": 0,
                          "Temp Written Blocks": 0
                        }
                      ]
                    }
                  ]
                }
              ]
            },
            "Settings": {
              "enable_hashjoin": "off",
              "enable_mergejoin": "off",
              "max_parallel_workers_per_gather": "0"
            },
            "Planning": {
              "Shared Hit Blocks": 23,
              "Shared Read Blocks": 4,
              "Shared Dirtied Blocks": 0,
              "Shared Written Blocks": 0,
              "Local Hit Blocks": 0,
              "Local Read Blocks": 0,
              "Local Dirtied Blocks": 0,
              "Local Written Blocks": 0,
              "Temp Read Blocks": 0,
              "Temp Written Blocks": 0
            },
            "Planning Time": 0.237,
            "Triggers": [
            ],
            "Execution Time": 3.401
          }
        ]
        """;

    /// <summary>The Memoize plan as psql prints FORMAT TEXT, with its <c>Estimates:</c> line and a <c>Settings:</c> line.</summary>
    public const string MemoizeText = """
                                                                            QUERY PLAN                                                                     
        ---------------------------------------------------------------------------------------------------------------------------------------------------
         HashAggregate  (cost=4164.62..4164.66 rows=4 width=13) (actual time=2.163..2.164 rows=2.00 loops=1)
           Group Key: c.region
           Batches: 1  Memory Usage: 32kB
           Buffers: shared hit=1978
           ->  Nested Loop  (cost=33.14..4151.45 rows=2635 width=5) (actual time=0.226..1.923 rows=2667.00 loops=1)
                 Buffers: shared hit=1978
                 ->  Bitmap Heap Scan on orders o  (cost=32.84..3051.34 rows=2635 width=4) (actual time=0.216..0.959 rows=2667.00 loops=1)
                       Recheck Cond: (placed_at < '2026-01-03 00:00:00+00'::timestamp with time zone)
                       Heap Blocks: exact=1373
                       Buffers: shared hit=1378
                       ->  Bitmap Index Scan on orders_placed_at_idx  (cost=0.00..32.19 rows=2635 width=0) (actual time=0.105..0.105 rows=2667.00 loops=1)
                             Index Cond: (placed_at < '2026-01-03 00:00:00+00'::timestamp with time zone)
                             Index Searches: 1
                             Buffers: shared hit=5
                 ->  Memoize  (cost=0.30..0.46 rows=1 width=9) (actual time=0.000..0.000 rows=1.00 loops=2667)
                       Cache Key: o.customer_id
                       Cache Mode: logical
                       Estimates: capacity=2323 distinct keys=2323 lookups=2635 hit percent=11.84%
                       Hits: 2467  Misses: 200  Evictions: 0  Overflows: 0  Memory Usage: 22kB
                       Buffers: shared hit=600
                       ->  Index Scan using customers_pkey on customers c  (cost=0.29..0.45 rows=1 width=9) (actual time=0.001..0.001 rows=1.00 loops=200)
                             Index Cond: (id = o.customer_id)
                             Index Searches: 200
                             Buffers: shared hit=600
         Settings: enable_hashjoin = 'off', enable_mergejoin = 'off', max_parallel_workers_per_gather = '0'
         Planning:
           Buffers: shared hit=4
         Planning Time: 0.075 ms
         Execution Time: 2.190 ms
        (29 rows)
        """;
}
