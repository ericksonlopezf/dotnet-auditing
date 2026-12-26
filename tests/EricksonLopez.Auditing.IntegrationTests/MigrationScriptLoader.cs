// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace EricksonLopez.Auditing.IntegrationTests;

internal static class MigrationScriptLoader
{
    public static string Load(string adapterDirectory, string scriptFileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", adapterDirectory, "Migrations", scriptFileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate, Encoding.UTF8);
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate migration script 'src/{adapterDirectory}/Migrations/{scriptFileName}' from '{AppContext.BaseDirectory}'.");
    }

    public static IReadOnlyList<string> SplitGoBatches(string sql)
    {
        var batches = Regex.Split(sql, @"^\s*GO\s*;?\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        var result = new List<string>(batches.Length);
        foreach (var batch in batches)
        {
            var trimmed = batch.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                result.Add(trimmed);
            }
        }
        return result;
    }

    public static IReadOnlyList<string> SplitOracleStatements(string sql)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inPlSql = false;

        using var reader = new StringReader(sql);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();

            if (trimmed == "/")
            {
                var stmt = current.ToString().Trim();
                if (!string.IsNullOrEmpty(stmt))
                {
                    result.Add(stmt);
                }
                current.Clear();
                inPlSql = false;
                continue;
            }

            if (trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            if (current.Length == 0 && string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (current.Length == 0 &&
                (trimmed.StartsWith("CREATE OR REPLACE TRIGGER", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("CREATE OR REPLACE FUNCTION", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("CREATE OR REPLACE PROCEDURE", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase)))
            {
                inPlSql = true;
            }

            current.AppendLine(line);

            if (!inPlSql && trimmed.EndsWith(';'))
            {
                var stmt = current.ToString().Trim();
                stmt = stmt.TrimEnd(';').Trim();
                if (!string.IsNullOrEmpty(stmt))
                {
                    result.Add(stmt);
                }
                current.Clear();
            }
        }

        var trailing = current.ToString().Trim().TrimEnd(';').Trim();
        if (!string.IsNullOrEmpty(trailing))
        {
            result.Add(trailing);
        }

        return result;
    }
}
