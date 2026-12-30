#nullable enable

using System.Data;
using System.Data.Common;

namespace Akka.Reminders.Sql.Shared;

internal sealed class SqlSchedulerScope
{
    private readonly string _parameterName;
    private readonly string? _scope;
    internal string Predicate { get; }
    internal bool IsNamed => _scope != null;

    internal SqlSchedulerScope(string? scope, IReadOnlyCollection<string> regions,
        bool pascalCase = false, bool bindWithoutPrefix = false)
    {
        if (scope == "default")
            throw new ArgumentException("Pass null to configure the default scheduler.", nameof(scope));
        if (scope != null && regions.Count == 0)
            throw new ArgumentException("A named scheduler must own at least one region.", nameof(regions));

        _scope = scope;
        _parameterName = bindWithoutPrefix ? "Scope" : "@Scope";
        var column = pascalCase ? "[Scope]" : "scope";
        Predicate = IsNamed ? $"{column} = @Scope AND " : $"{column} = 'default' AND ";
    }

    internal void Bind(DbCommand command)
    {
        if (_scope == null)
            return;

        var parameter = command.CreateParameter();
        parameter.ParameterName = _parameterName;
        parameter.DbType = DbType.String;
        parameter.Value = _scope;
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
