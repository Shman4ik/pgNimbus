namespace PgNimbus.Core.Tests;

/// <summary>
/// <see cref="InternalSql"/> marks the SQL pgNimbus sends on its own behalf so
/// the slow-query shortlist (<see cref="Monitoring.StatementStatsService"/>)
/// can tell it apart from what a user ran.
/// </summary>
public class InternalSqlTests
{
    [Test]
    public async Task Tag_puts_the_marker_after_the_first_word()
    {
        // PostgreSQL 19's pg_stat_statements drops a leading comment from the
        // text it stores, and keeps one after the first word (measured on 19.0).
        await Assert.That(InternalSql.Tag("SELECT 1")).IsEqualTo("SELECT /* pgNimbus */ 1");
        await Assert.That(InternalSql.Tag("\n  WITH x AS (SELECT 1)\nSELECT * FROM x"))
            .IsEqualTo("\n  WITH /* pgNimbus */ x AS (SELECT 1)\nSELECT * FROM x");
        await Assert.That(InternalSql.Tag("VALUES(1)")).IsEqualTo("VALUES /* pgNimbus */ (1)");
    }

    [Test]
    public async Task Tag_prefixes_text_that_does_not_start_with_a_word()
    {
        await Assert.That(InternalSql.Tag("(SELECT 1)")).IsEqualTo("/* pgNimbus */ (SELECT 1)");
        await Assert.That(InternalSql.Tag("pg_catalog.foo()")).IsEqualTo("/* pgNimbus */ pg_catalog.foo()");
    }

    [Test]
    public async Task IsTagged_reads_both_the_current_and_the_old_form()
    {
        await Assert.That(InternalSql.IsTagged("SELECT /* pgNimbus */ nspname FROM pg_namespace LIMIT $1")).IsTrue();
        await Assert.That(InternalSql.IsTagged("/* pgNimbus */ SELECT 1")).IsTrue();
        await Assert.That(InternalSql.IsTagged("SELECT x, '/* pgNimbus */' FROM t")).IsFalse();
    }

    [Test]
    public async Task IsTagged_is_true_for_a_tagged_statement()
    {
        await Assert.That(InternalSql.IsTagged(InternalSql.Tag("SELECT 1"))).IsTrue();
    }

    [Test]
    public async Task IsTagged_is_false_for_user_sql()
    {
        await Assert.That(InternalSql.IsTagged("SELECT * FROM customers")).IsFalse();
    }

    [Test]
    public async Task IsTagged_is_false_when_the_marker_appears_later_in_the_text()
    {
        // Only a *leading* marker counts — a user statement that happens to
        // mention the marker text midway through must not be treated as ours.
        await Assert.That(InternalSql.IsTagged("SELECT '/* pgNimbus */' AS note")).IsFalse();
    }
}
