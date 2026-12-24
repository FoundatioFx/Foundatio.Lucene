using Microsoft.EntityFrameworkCore;

namespace Foundatio.Lucene.EntityFramework.Tests;

public static class QueryableSqlExtensions
{
    /// <summary>
    /// Returns the SQL for a query.
    /// </summary>
    public static string ToSql(this IQueryable query) => query.ToQueryString();
}
