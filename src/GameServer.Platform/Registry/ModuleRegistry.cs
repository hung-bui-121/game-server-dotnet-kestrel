using System.Text.RegularExpressions;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Registry;

/// <summary>A module added to the host and how it was registered.</summary>
public sealed record RegisteredModule(IGameModule Module, ModuleDescriptor Descriptor, bool ServiceOnly);

/// <summary>
/// Everything modules declared: aggregates, commands, error codes, outbox projections (ARC-03, ARC-06, ARC-07).
/// Built while the host registers modules; validated once before serving traffic.
/// </summary>
public sealed partial class ModuleRegistry
{
    /// <summary>Aggregate every game must register (DAT-09).</summary>
    public const string RequiredProfileAggregate = "profile";

    private readonly List<RegisteredModule> _modules = [];
    private readonly Dictionary<string, CommandRegistration> _commandOverrides = new(StringComparer.Ordinal);
    private readonly List<string> _registrationErrors = [];
    private Dictionary<string, PlayerAggregateDescriptor>? _aggregates;
    private Dictionary<string, CommandRegistration>? _commands;
    private ErrorCodeCatalog? _errors;
    private HashSet<string>? _provisionedCollections;

    public IReadOnlyList<RegisteredModule> Modules => _modules;

    public IReadOnlyDictionary<string, PlayerAggregateDescriptor> Aggregates => _aggregates ??= BuildAggregates();

    public IReadOnlyDictionary<string, CommandRegistration> Commands => _commands ??= BuildCommands();

    public ErrorCodeCatalog Errors => _errors ??= BuildErrors();

    public IEnumerable<OutboxProjection> OutboxProjections => _modules.SelectMany(m => m.Descriptor.OutboxProjections);

    /// <summary>Collections refusing plain key-value writes: declared by modules, plus the platform key ring, gate and purge records.</summary>
    public IReadOnlySet<string> TransactionOnlyCollections() =>
        _modules.SelectMany(m => m.Descriptor.Collections).Where(c => c.TransactionOnly).Select(c => c.Name)
            .Append(PlatformCollections.DataProtection)
            .Append(PlatformCollections.Gate)
            .Append(PlatformCollections.AccountDeletions)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The state type and format of every aggregate collection (<c>pa_*</c>): the maintenance store checks due queries on state time
    /// members against them (review r1 M7, r2 m1).
    /// </summary>
    public IReadOnlyDictionary<string, AggregateStateStorage> AggregateStates() =>
        Aggregates.Values.ToDictionary(a => a.Collection, a => new AggregateStateStorage(a.StateType, a.StateFormat), StringComparer.Ordinal);

    /// <summary>
    /// Collections a development store (in-memory, File) accepts: <see cref="RequiredCollections"/> and the
    /// <see cref="RetiredCollections"/> (slice 019 review r2 m5), so documents an earlier version left in a retired collection (a File
    /// store folder written by <c>v0.7.0</c>) are loaded and the purge still treats them, as it does on Couchbase where the operator
    /// kept the collection. Provisioning uses <see cref="RequiredCollections"/> only: nothing creates a retired collection.
    /// </summary>
    public IReadOnlyList<string> KnownCollections() =>
        RequiredCollections().Concat(RetiredCollections.All.Select(r => r.Name)).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Collections to provision: platform collections, every <c>pa_*</c>, module collections and projection targets (DAT-07).</summary>
    public IReadOnlyList<string> RequiredCollections() =>
        new[]
            {
                GameServer.Platform.Commands.ReceiptDocument.Collection,
                PlatformCollections.DataProtection,
                PlatformCollections.Audit,
                PlatformCollections.Gate,
                PlatformCollections.Leases,
                PlatformCollections.AccountDeletions,
            }
            .Concat(Aggregates.Values.Select(a => a.Collection))
            .Concat(_modules.SelectMany(m => m.Descriptor.Collections).Select(c => c.Name))
            .Concat(OutboxProjections.Select(p => p.Collection))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// <see cref="RequiredCollections"/> as a set, built once: a claim marker outside it is a module bug the command context
    /// reports before its transaction read (T082 round 2, m1).
    /// </summary>
    internal IReadOnlySet<string> ProvisionedCollections => _provisionedCollections ??= RequiredCollections().ToHashSet(StringComparer.Ordinal);

    public void Add(IGameModule module, bool serviceOnly)
    {
        var descriptor = module.Describe();
        _modules.Add(new RegisteredModule(module, descriptor, serviceOnly));
        Invalidate();
    }

    /// <summary>Replaces the handler of a registered command (EXT-02). Applied after framework modules.</summary>
    public void ReplaceHandler(string operation, Type handlerType)
    {
        var current = _commandOverrides.GetValueOrDefault(operation)
            ?? _modules.SelectMany(m => m.Descriptor.Commands).FirstOrDefault(c => c.Descriptor.Operation == operation);
        if (current is null)
        {
            _registrationErrors.Add(
                $"[extensions] ReplaceHandler('{operation}'): no module registers this command. " +
                "Fix: register the module that owns the command before calling ConfigureExtensions.");
            return;
        }

        try
        {
            _commandOverrides[operation] = current.WithHandler(handlerType);
        }
        catch (ArgumentException ex)
        {
            _registrationErrors.Add($"[extensions] ReplaceHandler('{operation}'): {ex.Message}");
        }

        Invalidate();
    }

    public CommandRegistration GetCommand(string operation) =>
        Commands.TryGetValue(operation, out var registration)
            ? registration
            : throw new GameServerException(CoreErrorCodes.NotFound, $"Unknown command '{operation}'.");

    public PlayerAggregateDescriptor GetAggregate(string aggregateId) =>
        Aggregates.TryGetValue(aggregateId, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException($"Unknown aggregate '{aggregateId}'.");

    /// <summary>Returns every violation of the registration rules; empty when valid.</summary>
    public IReadOnlyList<string> Validate(GameServerOptions options, IGameConfig? config)
    {
        var errors = new List<string>(_registrationErrors);
        ValidateOptions(options, errors);
        ValidateModules(errors);
        ValidateAggregates(options, errors);
        ValidateCommands(options, errors);
        ValidateQueries(errors);
        ValidateAccountInitializers(errors);
        errors.AddRange(options.Commands.Validate());
        errors.AddRange(options.Queries.Validate());
        errors.AddRange(options.Aggregates.Validate());
        ValidateErrorCodes(errors);
        ValidateOutbox(errors);
        ValidateDeletion(errors);
        ValidateJobs(options, errors);
        if (config is not null)
        {
            errors.AddRange(ValidateConfig(config));
        }

        return errors;
    }

    /// <summary>
    /// The effective required config files of a module (data-model §2.1): <c>RequiredConfigFiles</c> ∪ required
    /// <c>ConfigFiles</c> ∪ the files of its <c>ConfigCatalogs</c> it does not declare optional. A file named twice counts once.
    /// </summary>
    internal static IReadOnlyList<string> RequiredConfigFiles(ModuleDescriptor descriptor)
    {
        var optional = descriptor.ConfigFiles.Where(f => f.IsOptional).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        return descriptor.RequiredConfigFiles
            .Concat(descriptor.ConfigFiles.Where(f => !f.IsOptional).Select(f => f.Name))
            .Concat(descriptor.ConfigCatalogs.SelectMany(c => c.Files).Where(f => !optional.Contains(f)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>One line per (module, missing required file); the only source of the required-file line (host and test kit).</summary>
    internal IReadOnlyList<string> ValidateConfig(IGameConfig config)
    {
        var errors = new List<string>();
        foreach (var module in _modules)
        {
            foreach (var file in RequiredConfigFiles(module.Descriptor).Where(f => !config.HasFile(f)))
            {
                errors.Add(
                    $"[module {module.Descriptor.Name}] required config file '{file}' is missing. " +
                    "Fix: add it to config/base/manifest.json 'files' and to config/base (CFG-01).");
            }
        }

        return errors;
    }

    private static void ValidateOptions(GameServerOptions options, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(options.GameId) || !ScopeIdPattern().IsMatch(options.GameId))
        {
            errors.Add(
                $"[deployment] GameServer:GameId '{options.GameId}' is missing or invalid. " +
                "Fix: set GameServer:GameId (lowercase letters, digits, '_', max 24) in deployment config (ARC-10).");
        }

        if (string.IsNullOrWhiteSpace(options.EnvironmentId) || !ScopeIdPattern().IsMatch(options.EnvironmentId))
        {
            errors.Add(
                $"[deployment] GameServer:EnvironmentId '{options.EnvironmentId}' is missing or invalid. " +
                "Fix: set GameServer:EnvironmentId in deployment config (ARC-10).");
        }

        errors.AddRange(options.ValidateBackgroundWork());
        errors.AddRange(options.ValidateStaging());
    }

    private void ValidateModules(List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            if (!names.Add(module.Descriptor.Name))
            {
                errors.Add($"[module {module.Descriptor.Name}] registered twice. Fix: call AddModule once per module.");
            }
        }

        foreach (var module in _modules)
        {
            foreach (var dependency in module.Descriptor.DependsOn.Where(d => !names.Contains(d)))
            {
                errors.Add(
                    $"[module {module.Descriptor.Name}] depends on module '{dependency}' which is not registered. " +
                    $"Fix: AddModule the '{dependency}' module before '{module.Descriptor.Name}'.");
            }
        }
    }

    private void ValidateAggregates(GameServerOptions options, List<string> errors)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var aggregate in module.Descriptor.Aggregates)
            {
                var owner = module.Descriptor.Name;
                if (!PlayerAggregateDescriptor.IsValidId(aggregate.AggregateId))
                {
                    errors.Add($"[module {owner}] aggregate id '{aggregate.AggregateId}' is invalid. Fix: use [a-z][a-z0-9_]{{1,31}}.");
                }

                if (!seen.TryAdd(aggregate.AggregateId, owner))
                {
                    errors.Add(
                        $"[module {owner}] aggregate '{aggregate.AggregateId}' is already registered by module '{seen[aggregate.AggregateId]}'. " +
                        "Fix: aggregate ids must be unique per game.");
                }

                if (aggregate.SchemaVersion < 1)
                {
                    errors.Add($"[module {owner}] aggregate '{aggregate.AggregateId}' has schemaVersion {aggregate.SchemaVersion}. Fix: start at 1.");
                }

                for (var version = 1; version < aggregate.SchemaVersion; version++)
                {
                    var count = aggregate.Upgraders.Count(u => u.FromVersion == version);
                    if (count != 1)
                    {
                        errors.Add(
                            $"[module {owner}] aggregate '{aggregate.AggregateId}' needs exactly one upgrader from v{version} (found {count}). " +
                            "Fix: register an IAggregateUpgrader per version step (DAT-02).");
                    }
                }

                if (aggregate.WarnBytes <= 0 || aggregate.WarnBytes > aggregate.HardBytes || aggregate.HardBytes > PlayerAggregateDescriptor.DefaultHardBytes)
                {
                    errors.Add(
                        $"[module {owner}] aggregate '{aggregate.AggregateId}' size budget {aggregate.WarnBytes}/{aggregate.HardBytes} is invalid. " +
                        "Fix: 0 < warn <= hard <= 65536 (DAT-09).");
                }

                // Required members and the compact round trip of every member (review r1 M6: an initializer trap fails startup too).
                errors.AddRange(CompactStateRules.CheckRegistration(owner, aggregate));
            }
        }

        // An out-of-range MaxAggregatesPerGame gets only its range line (CommandSettings.Validate); the count uses the DAT-09 maximum.
        var maxAggregates = options.Commands.EffectiveMaxAggregatesPerGame;
        if (seen.Count > maxAggregates)
        {
            errors.Add(
                $"[deployment] {seen.Count} player aggregates registered (max {maxAggregates}). " +
                "Fix: merge aggregates or remove modules (DAT-09).");
        }

        if (!seen.ContainsKey(RequiredProfileAggregate))
        {
            errors.Add(
                $"[deployment] required aggregate '{RequiredProfileAggregate}' is not registered. " +
                "Fix: AddModule<IdentityModule>() (DAT-09).");
        }

        ValidateSplits(errors);
    }

    private void ValidateCommands(GameServerOptions options, List<string> errors)
    {
        var aggregates = _modules.SelectMany(m => m.Descriptor.Aggregates).Select(a => a.AggregateId).ToHashSet(StringComparer.Ordinal);
        var permissions = _modules.SelectMany(m => m.Descriptor.Permissions).ToHashSet(StringComparer.Ordinal);
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var module in _modules)
        {
            foreach (var command in module.Descriptor.Commands)
            {
                var owner = module.Descriptor.Name;
                var d = command.Descriptor;
                if (!OperationPattern().IsMatch(d.Operation))
                {
                    errors.Add($"[module {owner}] command '{d.Operation}' has an invalid name. Fix: use '<module>.<command>' in lowercase.");
                }

                if (!seen.TryAdd(d.Operation, owner))
                {
                    errors.Add(
                        $"[module {owner}] command '{d.Operation}' is already registered by module '{seen[d.Operation]}'. " +
                        "Fix: use ConfigureExtensions(x => x.ReplaceHandler(...)) to override a handler (ARC-07).");
                }

                if (d.Touches.Count is < 1 or > CommandDescriptor.MaxTouches || d.Touches.Distinct().Count() != d.Touches.Count)
                {
                    errors.Add(
                        $"[module {owner}] command '{d.Operation}' touches {d.Touches.Count} aggregates. " +
                        $"Fix: declare 1..{CommandDescriptor.MaxTouches} distinct aggregates in Touches (DAT-09).");
                }

                foreach (var id in d.Touches.Concat(d.Reads).Where(id => !aggregates.Contains(id)))
                {
                    errors.Add($"[module {owner}] command '{d.Operation}' references unknown aggregate '{id}'. Fix: register the aggregate or fix Touches/Reads.");
                }

                errors.AddRange(ScopeResolverFaults(owner, command));
                errors.AddRange(CounterpartyFaults(owner, command, aggregates));

                if (d.MaxClaimMarkers is < 0 or > CommandDescriptor.MaxClaimMarkersLimit)
                {
                    errors.Add(
                        $"[module {owner}] command '{d.Operation}' allows {d.MaxClaimMarkers} claim markers. " +
                        $"Fix: use 0..{CommandDescriptor.MaxClaimMarkersLimit} (DAT-04).");
                }

                if (d.Profile is SecurityProfile.Public)
                {
                    errors.Add($"[module {owner}] command '{d.Operation}' uses profile Public. Fix: commands need an authenticated actor.");
                }

                if (d.Profile is SecurityProfile.Gm && (d.Permission is null || !permissions.Contains(d.Permission)))
                {
                    errors.Add(
                        $"[module {owner}] GM command '{d.Operation}' requires permission '{d.Permission}' which is not in any module's permission catalog. " +
                        "Fix: declare the permission in ModuleDescriptor.Permissions (SEC-07).");
                }

                // Every registered Dev command, mapped or not (service-only module, player API off, no route), FG-010.
                if (d.Profile is SecurityProfile.Dev && !options.AllowsDevProfile)
                {
                    errors.Add(
                        $"[module {owner}] command '{d.Operation}' has profile Dev in deployment environment '{options.DeploymentEnvironment}' " +
                        $"(environment id '{options.EnvironmentId}'). Fix: register Dev (cheat) modules only when the Dev profile is allowed " +
                        "(GameServerOptions.AllowsDevProfile: Development/Test, flavors local and dev; Staging with " +
                        $"{StagingSettings.AllowCheatModuleKey}=true) (OPS-09).");
                }
            }
        }
    }

    private void ValidateErrorCodes(List<string> errors)
    {
        var ranges = new List<(string Owner, int Start, int End)> { ("core", CoreErrorCodes.RangeStart, CoreErrorCodes.RangeEnd) };
        var names = CoreErrorCodes.All.Codes.ToDictionary(c => c.Name, _ => "core", StringComparer.Ordinal);
        var numbers = CoreErrorCodes.All.Codes.ToDictionary(c => c.Number, _ => "core");

        foreach (var module in _modules)
        {
            var owner = module.Descriptor.Name;
            var set = module.Descriptor.ErrorCodes;
            if (set.IsNone)
            {
                continue;
            }

            foreach (var other in ranges.Where(r => set.RangeStart <= r.End && r.Start <= set.RangeEnd))
            {
                errors.Add(
                    $"[module {owner}] error-code range {set.RangeStart}-{set.RangeEnd} overlaps '{other.Owner}' ({other.Start}-{other.End}). " +
                    "Fix: choose a free range (API-11).");
            }

            ranges.Add((owner, set.RangeStart, set.RangeEnd));

            foreach (var code in set.Codes)
            {
                if (code.Number < set.RangeStart || code.Number > set.RangeEnd)
                {
                    errors.Add($"[module {owner}] error code {code} is outside the module range {set.RangeStart}-{set.RangeEnd}.");
                }

                if (!ErrorNamePattern().IsMatch(code.Name))
                {
                    errors.Add($"[module {owner}] error code name '{code.Name}' is invalid. Fix: use UPPER_SNAKE_CASE.");
                }

                if (!names.TryAdd(code.Name, owner))
                {
                    errors.Add($"[module {owner}] error code name '{code.Name}' duplicates one from '{names[code.Name]}' (ARC-07).");
                }

                if (!numbers.TryAdd(code.Number, owner))
                {
                    errors.Add($"[module {owner}] error code number {code.Number} duplicates one from '{numbers[code.Number]}' (ARC-07).");
                }
            }
        }
    }

    private void ValidateOutbox(List<string> errors)
    {
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var projection in module.Descriptor.OutboxProjections)
            {
                if (!kinds.TryAdd(projection.Kind, module.Descriptor.Name))
                {
                    errors.Add($"[module {module.Descriptor.Name}] outbox kind '{projection.Kind}' is already projected by '{kinds[projection.Kind]}'.");
                }
            }
        }
    }

    private void Invalidate()
    {
        _aggregates = null;
        _commands = null;
        _queries = null;
        _errors = null;
        _deletionPlan = null;
        _provisionedCollections = null;
        _splits = null;
    }

    private Dictionary<string, PlayerAggregateDescriptor> BuildAggregates()
    {
        var result = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        foreach (var aggregate in _modules.SelectMany(m => m.Descriptor.Aggregates))
        {
            result.TryAdd(aggregate.AggregateId, aggregate);
        }

        return result;
    }

    private Dictionary<string, CommandRegistration> BuildCommands()
    {
        var result = new Dictionary<string, CommandRegistration>(StringComparer.Ordinal);
        foreach (var command in _modules.SelectMany(m => m.Descriptor.Commands))
        {
            result.TryAdd(command.Descriptor.Operation, command);
        }

        foreach (var (operation, registration) in _commandOverrides)
        {
            result[operation] = registration;
        }

        return result;
    }

    private ErrorCodeCatalog BuildErrors() =>
        new(CoreErrorCodes.All.Codes.Concat(_modules.SelectMany(m => m.Descriptor.ErrorCodes.Codes)));

    [GeneratedRegex("^[a-z0-9_]{1,24}$")]
    private static partial Regex ScopeIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9_]*\\.[a-z][a-z0-9_]*$")]
    private static partial Regex OperationPattern();

    /// <summary>True when <paramref name="operation"/> has the shape of a command operation, <c>&lt;module&gt;.&lt;name&gt;</c>.</summary>
    internal static bool IsOperationName(string operation) => OperationPattern().IsMatch(operation);

    [GeneratedRegex("^[A-Z][A-Z0-9_]*$")]
    private static partial Regex ErrorNamePattern();
}

/// <summary>Collections owned by the platform itself (not by a module).</summary>
public static class PlatformCollections
{
    /// <summary>Shared Data Protection key ring, one document <c>keyring</c> (OPS-04).</summary>
    public const string DataProtection = "dataprotection";

    /// <summary>Audit entries of the deployment (GM changes, platform key creation — SEC-14), whether or not module gm is registered.</summary>
    public const string Audit = GameServer.Commands.AuditExtensions.OutboxKind;

    /// <summary>Maintenance flag and minimum client versions, document <c>gate</c> (GATE-01, GATE-02).</summary>
    public const string Gate = "gate";

    /// <summary>Job leases <c>leases::{jobName}</c>, key-value with CAS (JOB-01).</summary>
    public const string Leases = "leases";

    /// <summary>Purge progress and purge records <c>deletion::{playerId}</c>, transaction-only (PRIV-01, FR-017, FR-018).</summary>
    public const string AccountDeletions = "account_deletions";
}
