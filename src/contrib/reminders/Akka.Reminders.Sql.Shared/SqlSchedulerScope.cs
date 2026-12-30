#nullable enable

using System.Data;
using System.Data.Common;

namespace Akka.Reminders.Sql.Shared;

internal sealed class SqlSchedulerScope
{
    internal static readonly SqlSchedulerScope Default = new(null, []);
    internal static readonly SqlSchedulerScope UnprefixedDefault = new(null, [], bindWithoutPrefix: true);
    internal static readonly SqlSchedulerScope PascalCaseDefault = new(null, [], pascalCase: true);

    private readonly string _parameterName;
    private readonly string? _scope;
    internal string Predicate { get; }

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
        Predicate = scope != null ? $"{column} = @Scope AND " : $"{column} = 'default' AND ";
    }

    internal void Bind(DbCommand command)
    {
        if (_scope != null)
            BindValue(command, _scope);
    }

    internal void BindInsert(DbCommand command) => BindValue(command, _scope ?? "default");

    private void BindValue(DbCommand command, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = _parameterName;
        parameter.DbType = DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
