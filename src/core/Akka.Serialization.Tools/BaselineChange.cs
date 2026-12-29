//-----------------------------------------------------------------------
// <copyright file="BaselineChange.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using static Akka.Serialization.Tools.WireProject;

namespace Akka.Serialization.Tools;

internal sealed record BaselineChange(Input? Before, Input After)
{
    private readonly string _staged = Path.Combine(Path.GetDirectoryName(After.Path)!, Path.GetRandomFileName());

    private string Backup => _staged + ".bak";

    // Stage all changes before publishing any of them. A promotion replaces both files,
    // so restore earlier entries if a later rename fails (e.g. a locked Unshipped file).
    internal static void Apply(IReadOnlyList<BaselineChange> changes, IReadOnlyList<Input> originals, bool preview,
        CancellationToken token)
    {
        foreach (var change in changes)
            change.CheckTarget();
        if (preview)
            return;

        var committed = 0;
        try
        {
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(change.After.Path)!);
                File.WriteAllText(change._staged, change.After.Content);
            }

            // An update must also recheck Shipped, even though it writes only Unshipped.
            foreach (var file in originals)
                CheckUnchanged(file);
            token.ThrowIfCancellationRequested();

            foreach (var change in changes)
            {
                change.CheckTarget();
                if (change.Before is null)
                    File.Move(change._staged, change.After.Path);
                else
                    File.Replace(change._staged, change.After.Path, change.Backup);
                committed++;
            }
        }
        catch
        {
            while (committed > 0)
            {
                var change = changes[--committed];
                CheckUnchanged(change.After);
                if (change.Before is null)
                    File.Delete(change.After.Path);
                else
                    File.Move(change.Backup, change.After.Path, overwrite: true);
            }
            throw;
        }
        finally
        {
            foreach (var change in changes)
                File.Delete(change._staged);
        }

        foreach (var change in changes)
            File.Delete(change.Backup);
    }

    private void CheckTarget()
    {
        if (Before is not null)
            CheckUnchanged(Before);
        else if (File.Exists(After.Path) || Directory.Exists(After.Path))
            throw new IOException($"Refusing to overwrite a conflicting file at {After.Path}");
    }

    private static void CheckUnchanged(Input file)
    {
        if (File.ReadAllText(file.Path) != file.Content)
            throw new IOException($"Refusing to write because '{file.Path}' changed during inspection.");
    }
}
