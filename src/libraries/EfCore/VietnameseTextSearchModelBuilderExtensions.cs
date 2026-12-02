using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.SharedKernel.Persistence;

internal static class VietnameseTextSearchModelBuilderExtensions
{
    private static readonly StringTypeMapping TextTypeMapping = new("text", DbType.String);

    public static ModelBuilder RegisterVietnameseTextSearch(this ModelBuilder modelBuilder, DatabaseFacade database)
    {
        if (database.ProviderName is null
            || !database.ProviderName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
        {
            return modelBuilder;
        }

        var foldMethod = typeof(VietnameseTextSearch).GetMethod(
            nameof(VietnameseTextSearch.Fold),
            [typeof(string)])
            ?? throw new InvalidOperationException("Cannot locate VietnameseTextSearch.Fold(string?).");

        modelBuilder.HasDbFunction(foldMethod)
            .HasTranslation(args =>
            {
                var input = args[0];
                var empty = new SqlConstantExpression(Expression.Constant(string.Empty), TextTypeMapping);
                var coalesce = new SqlFunctionExpression(
                    "coalesce",
                    [input, empty],
                    nullable: false,
                    argumentsPropagateNullability: [false, false],
                    typeof(string),
                    TextTypeMapping);
                var lower = new SqlFunctionExpression(
                    "lower",
                    [coalesce],
                    nullable: false,
                    argumentsPropagateNullability: [false],
                    typeof(string),
                    TextTypeMapping);
                var fromChars = new SqlConstantExpression(
                    Expression.Constant(VietnameseTextSearch.PostgresTranslateFromChars),
                    TextTypeMapping);
                var toChars = new SqlConstantExpression(
                    Expression.Constant(VietnameseTextSearch.PostgresTranslateToChars),
                    TextTypeMapping);

                return new SqlFunctionExpression(
                    "translate",
                    [lower, fromChars, toChars],
                    nullable: false,
                    argumentsPropagateNullability: [false, false, false],
                    typeof(string),
                    TextTypeMapping);
            });

        return modelBuilder;
    }
}
