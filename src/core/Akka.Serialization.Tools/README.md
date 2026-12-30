# Akka.Serialization.Tools

Use the `dotnet akka-wire` command with a matching version of `Akka.Serialization.V2`.
It records the MessagePack contract of a generated serializer without creating sample messages.
The V2 generator checks that contract on every build after you opt in.

From a C# project with a local tool manifest, run the following commands.

```shell
dotnet tool install --local Akka.Serialization.Tools --prerelease
dotnet build -c Release
dotnet akka-wire describe
```

If you are still designing the serializer, stop here. To start tracking it, run
`dotnet akka-wire init` and commit both files under `WireContracts/`. If you have multiple
serializers, choose one with `--serializer ID`. At release, review the entries and run
`dotnet akka-wire promote` to protect the published contract.

Preview new fields with `dotnet akka-wire update --dry-run`, then run `dotnet akka-wire update`
to record compatible changes. Use `dotnet akka-wire check` to verify tracked serializers.
Use `dotnet akka-wire check --all` to require a baseline for every generated serializer in
the project. In CI, add `--against DIRECTORY` to compare with a trusted copy of the previous
release's wire contracts.

Baselines written by version 1.6.0-rc.2 repeat each nested type and enum at every use. Run
`dotnet akka-wire migrate` once to record each of them once. It keeps every shipped entry.

Run `dotnet akka-wire --help` for all options. Only inspect trusted projects because the tool
executes their build targets and source generators.
