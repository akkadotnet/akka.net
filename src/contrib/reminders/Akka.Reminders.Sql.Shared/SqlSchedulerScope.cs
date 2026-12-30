#nullable enable

using System.Data;
using System.Data.Common;

namespace Akka.Reminders.Sql.Shared;

// Region assignments only come from configuration. Bind their values like any other user input.
internal sealed class SqlSchedulerScope
{
    private readonly string[] _regions;
    private readonly BatchParameter _regionNames;
    private readonly string _scopeName;
    private readonly string? _scope;
    internal string Predicate { get; }
    internal bool IsNamed => _scope != null;

    internal SqlSchedulerScope(string? scope, IReadOnlyCollection<string> regions,
        bool pascalCase = false, bool bindWithoutPrefix = false)
    {
        _regions = regions.ToArray();
        _regionNames = new BatchParameter(bindWithoutPrefix ? "Region" : "@Region", _regions.Length);
        _scopeName = bindWithoutPrefix ? "Scope" : "@Scope";
        _scope = scope;
        var column = pascalCase ? "[Scope]" : "scope";
        var region = pascalCase ? "ShardRegionName COLLATE Latin1_General_100_BIN2" : "shard_region_name";
        if (_regions.Length == 0)
        {
            if (scope != null)
                throw new ArgumentException("A named scheduler must own at least one region.", nameof(regions));
            Predicate = $"{column} IS NULL AND ";
            return;
        }

        // Legacy rows have no scope. Only the current owner of their region may pick them up.
        var parameters = string.Join(", ", Enumerable.Range(0, _regions.Length)
            .Select(i => bindWithoutPrefix ? "@" + _regionNames[i] : _regionNames[i]));
        Predicate = scope == null
            ? $"{column} IS NULL AND {region} NOT IN ({parameters}) AND "
            : $"({column} = @Scope OR {column} IS NULL) AND {region} IN ({parameters}) AND ";
    }

    internal void BindScan(DbCommand command)
    {
        BindWrite(command);
        for (var i = 0; i < _regions.Length; i++)
            Bind(command, _regionNames[i], _regions[i]);
    }

    internal void BindWrite(DbCommand command)
    {
        if (_scope != null)
            Bind(command, _scopeName, _scope);
    }

    private static void Bind(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    internal static SqlSchedulerScope? Resolve(SqlSchedulerScope? configured, bool hasColumn, bool pascalCase = false)
    {
        if (hasColumn)
            return configured ?? new SqlSchedulerScope(null, [], pascalCase);
        if (configured != null)
            throw new InvalidOperationException("WithScheduler requires the scope column. Enable AutoInitialize or apply the SQL migration in docs/migrations/scope.");
        return null;
    }
}
