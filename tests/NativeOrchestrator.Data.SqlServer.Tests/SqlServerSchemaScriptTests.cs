using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace NativeOrchestrator.Tests;

/// <summary><c>Scripts/saga.sql</c>, the only definition of the database: it matches the EF Core mapping and can run again.</summary>
public sealed class SqlServerSchemaScriptTests
{
  // Every column, index and foreign key, one line each. Column order doesn't matter.
  private const string DescribeSchema = """
    SELECT CONCAT_WS(' ', 'column', t.name, c.name, ty.name, c.max_length, c.precision, c.scale, 'null', c.is_nullable, 'identity', c.is_identity, 'default', OBJECT_DEFINITION(c.default_object_id))
    FROM sys.tables t
    JOIN sys.columns c ON c.object_id = t.object_id
    JOIN sys.types ty ON ty.user_type_id = c.user_type_id
    WHERE t.schema_id = SCHEMA_ID('saga')
    UNION ALL
    SELECT CONCAT_WS(' ', 'index', t.name, i.name, i.type, 'unique', i.is_unique, 'pk', i.is_primary_key, i.filter_definition,
      (SELECT STRING_AGG(CONCAT(COL_NAME(ic.object_id, ic.column_id), ':', ic.is_descending_key, ic.is_included_column), ',') WITHIN GROUP (ORDER BY ic.key_ordinal, ic.index_column_id)
       FROM sys.index_columns ic
       WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id))
    FROM sys.tables t
    JOIN sys.indexes i ON i.object_id = t.object_id
    WHERE t.schema_id = SCHEMA_ID('saga')
    UNION ALL
    SELECT CONCAT_WS(' ', 'foreign key', f.name, OBJECT_NAME(f.parent_object_id), COL_NAME(fc.parent_object_id, fc.parent_column_id),
      OBJECT_NAME(f.referenced_object_id), COL_NAME(fc.referenced_object_id, fc.referenced_column_id), f.delete_referential_action)
    FROM sys.foreign_keys f
    JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = f.object_id
    WHERE f.schema_id = SCHEMA_ID('saga')
    """;

  private readonly SqlServerFixture _fixture;

  public SqlServerSchemaScriptTests(SqlServerFixture fixture)
  {
    _fixture = fixture;
  }

  [Fact]
  public async Task The_script_creates_the_schema_that_the_mapping_expects()
  {
    var scripted = await _fixture.CreateDatabaseAsync();
    var mapped = await _fixture.CreateEmptyDatabaseAsync();
    await using (var context = SqlServerFixture.CreateContext(mapped))
      await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(TestContext.Current.CancellationToken);

    var expected = await DescribeAsync(mapped);

    Assert.NotEmpty(expected);
    Assert.Equal(expected, await DescribeAsync(scripted));
  }

  [Fact]
  public async Task Running_the_script_again_restores_what_is_missing_and_keeps_the_data()
  {
    var token = TestContext.Current.CancellationToken;
    var connectionString = await _fixture.CreateDatabaseAsync();
    var complete = await DescribeAsync(connectionString);
    await using var context = SqlServerFixture.CreateContext(connectionString);
    context.Sagas.Add(SagaRecord.Create(Guid.CreateVersion7(), "kept", null, null, "{}", DateTimeOffset.UtcNow));
    await context.SaveChangesAsync(token);
    await context.Database.ExecuteSqlRawAsync("DROP TABLE saga.MaintenanceLeases; DROP INDEX IX_Sagas_CompletedAtUtc ON saga.Sagas;", token);

    await SqlServerFixture.RunSchemaScriptAsync(connectionString);

    Assert.Equal(complete, await DescribeAsync(connectionString));
    Assert.Equal(1, await context.Sagas.CountAsync(token));
  }

  private static async Task<List<string>> DescribeAsync(string connectionString)
  {
    var lines = new List<string>();
    await using var connection = new SqlConnection(connectionString);
    await connection.OpenAsync(TestContext.Current.CancellationToken);
    await using var command = new SqlCommand(DescribeSchema, connection);
    await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
    while (await reader.ReadAsync(TestContext.Current.CancellationToken))
      lines.Add(reader.GetString(0));

    lines.Sort(StringComparer.Ordinal);
    return lines;
  }
}
