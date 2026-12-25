using System.Collections.Immutable;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;

namespace Hypera.Plugins;

/// <summary>
/// Decides which enabled plugin runs which extension instruction. An instruction name has at most one owner, and
/// an owner never changes. Reason codes are <c>HPX2001</c> to <c>HPX2099</c>.
/// </summary>
public static class PluginBinder
{
    private const int Game = -1;

    /// <summary>The plugins are in the player's order, the first one goes first.</summary>
    public static BindingReport Bind(ImmutableArray<ExtensionImport> gameImports, IReadOnlyList<BindingCandidate> plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        var binding = new Binding(gameImports.IsDefault ? [] : gameImports, plugins);
        binding.Run();
        return binding.Report();
    }

    /// <summary>Instructions of one plugin that are bound together.</summary>
    private sealed class Group(int plugin, int order)
    {
        public int Plugin { get; } = plugin;
        public int Order { get; } = order;
        public List<PluginInstruction> Members { get; } = [];
        public bool Claimed { get; set; }

        /// <summary>The first time the group was passed over because another plugin owned a member.</summary>
        public Blocked? Blocked { get; set; }

        /// <summary>Each unit whose declaration kept the group from being taken.</summary>
        public List<Misfit> Misfits { get; } = [];
    }

    // Claims counts the groups that were taken before, so that a later event is not given as the reason for an
    // earlier decision.
    private sealed record Blocked(string Needed, string Member, int Owner, int Claims);

    private sealed record Misfit(
        string Needed, int Plugin, int Unit, ExtensionImport Import, PluginInstruction Member, int Claims);

    private readonly record struct Offer(Group Group, PluginInstruction Instruction, int Claim = 0);

    private sealed class Binding
    {
        private readonly ImmutableArray<ExtensionImport> _gameImports;
        private readonly IReadOnlyList<BindingCandidate> _plugins;
        private readonly List<Group>[] _groups;

        /// <summary>Who offers a name, in the player's order.</summary>
        private readonly Dictionary<string, List<Offer>> _offers = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Offer> _owners = new(StringComparer.OrdinalIgnoreCase);
        private readonly bool[] _joined;
        private int _claims;
        private Dictionary<string, List<(int Unit, ExtensionSignature Written)>>? _users;
        private readonly Dictionary<string, Binding> _trials = new(StringComparer.Ordinal);
        private long _adviceBudget = 50_000;

        // Units in the order in which they joined, waiting for their used and for their declared instructions.
        private readonly Queue<int> _used = new([Game]);
        private readonly Queue<int> _declared = new([Game]);

        public Binding(ImmutableArray<ExtensionImport> gameImports, IReadOnlyList<BindingCandidate> plugins)
        {
            _gameImports = gameImports;
            _plugins = plugins;
            _groups = new List<Group>[plugins.Count];
            _joined = new bool[plugins.Count];
            for (int i = 0; i < plugins.Count; i++)
            {
                if (plugins[i] is { IsAlwaysLinked: true, Obstacle: null })
                {
                    Join(i);
                }

                List<Group> groups = _groups[i] = [];
                var named = new Dictionary<string, Group>(StringComparer.Ordinal);
                foreach (PluginInstruction instruction in plugins[i].Instructions)
                {
                    Group? group = null;
                    if (instruction.Group is null || !named.TryGetValue(instruction.Group, out group))
                    {
                        group = new Group(i, groups.Count);
                        groups.Add(group);
                        if (instruction.Group is not null)
                        {
                            named.Add(instruction.Group, group);
                        }
                    }

                    group.Members.Add(instruction);
                    if (!_offers.TryGetValue(instruction.Signature.Name, out List<Offer>? offers))
                    {
                        _offers.Add(instruction.Signature.Name, offers = []);
                    }

                    offers.Add(new(group, instruction));
                }
            }
        }

        public void Run()
        {
            while (true)
            {
                if (_used.TryDequeue(out int unit))
                {
                    Pass(unit, used: true);
                }
                else if (_declared.TryDequeue(out unit))
                {
                    Pass(unit, used: false);
                }
                else
                {
                    return;
                }
            }
        }

        private ImmutableArray<ExtensionImport> ImportsOf(int unit) =>
            unit == Game ? _gameImports : _plugins[unit].Imports;

        private void Pass(int unit, bool used)
        {
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var named = new Dictionary<string, List<ExtensionImport>>(StringComparer.OrdinalIgnoreCase);
            var groups = new HashSet<Group>();
            foreach (ExtensionImport import in ImportsOf(unit))
            {
                string name = import.Signature.Name;
                if (!named.TryGetValue(name, out List<ExtensionImport>? same))
                {
                    named.Add(name, same = []);
                }

                same.Add(import);
                if (import.IsUsed == used && !_owners.ContainsKey(name))
                {
                    needed.Add(name);
                    foreach (Offer offer in _offers.GetValueOrDefault(name) ?? [])
                    {
                        if (offer.Group.Plugin != unit && _plugins[offer.Group.Plugin].Obstacle is null)
                        {
                            groups.Add(offer.Group);
                        }
                    }
                }
            }

            foreach (Group group in groups.OrderBy(static g => g.Plugin).ThenBy(static g => g.Order))
            {
                Take(group, unit, needed, named);
            }
        }

        private void Take(Group group, int unit, HashSet<string> needed, Dictionary<string, List<ExtensionImport>> named)
        {
            string? wanted = null;
            Misfit? misfit = null;
            string? blocker = null;
            int blockerOwner = int.MaxValue;
            foreach (PluginInstruction member in group.Members)
            {
                string name = member.Signature.Name;
                if (_owners.TryGetValue(name, out Offer owner))
                {
                    // Of several owners in the way, the one that goes first matters to the player.
                    if (!IsOneState(owner.Group, group) && owner.Group.Plugin < blockerOwner)
                    {
                        (blocker, blockerOwner) = (name, owner.Group.Plugin);
                    }
                }
                else if (needed.Contains(name))
                {
                    wanted ??= name;
                }
            }

            if (wanted is null)
            {
                return;
            }

            foreach (PluginInstruction member in group.Members)
            {
                if (!(_owners.TryGetValue(member.Signature.Name, out Offer owner) && IsOneState(owner.Group, group))
                    && named.TryGetValue(member.Signature.Name, out List<ExtensionImport>? imports)
                    && imports.Find(i => !i.Signature.CanBeServedBy(member.Signature)) is { } import)
                {
                    misfit = new(wanted, group.Plugin, unit, import, member, _claims);
                    break;
                }
            }

            if (misfit is not null)
            {
                group.Misfits.Add(misfit);
            }

            if (blocker is not null)
            {
                group.Blocked ??= new(wanted, blocker, blockerOwner, _claims);
            }

            if (misfit is not null || blocker is not null)
            {
                return;
            }

            group.Claimed = true;
            foreach (PluginInstruction member in group.Members)
            {
                if (needed.Contains(member.Signature.Name) || !IsPatched(group, member))
                {
                    _owners.TryAdd(member.Signature.Name, new(group, member, _claims));
                }
            }

            _claims++;

            Join(group.Plugin);
        }

        private bool IsOneState(Group one, Group other) => _plugins[one.Plugin].State == _plugins[other.Plugin].State;

        private bool IsPatched(Group group, PluginInstruction member) => _offers[member.Signature.Name].Exists(
            o => o.Group.Plugin < group.Plugin && IsOneState(o.Group, group) && _plugins[o.Group.Plugin].Obstacle is null);

        private void Join(int plugin)
        {
            if (!_joined[plugin])
            {
                _joined[plugin] = true;
                _used.Enqueue(plugin);
                _declared.Enqueue(plugin);
            }
        }

        public BindingReport Report()
        {
            var instructions = ImmutableArray.CreateBuilder<InstructionBinding>();
            for (int unit = Game; unit < _plugins.Count; unit++)
            {
                if (unit != Game && !_joined[unit])
                {
                    continue;
                }

                ImmutableArray<ExtensionImport> imports = ImportsOf(unit);
                for (int i = 0; i < imports.Length; i++)
                {
                    instructions.Add(Instruction(unit, i, imports[i]));
                }
            }

            var states = ImmutableArray.CreateBuilder<PluginBinding>(_plugins.Count);
            for (int i = 0; i < _plugins.Count; i++)
            {
                states.Add(Plugin(i));
            }

            return new(instructions.ToImmutable(), states.MoveToImmutable()) { Conflicts = Conflicts() };
        }

        private ImmutableArray<PluginConflict> Conflicts()
        {
            var conflicts = ImmutableArray.CreateBuilder<PluginConflict>();
            foreach ((string name, Offer owner) in _owners)
            {
                BindingCandidate winner = _plugins[owner.Group.Plugin];
                foreach (Offer offer in _offers[name])
                {
                    BindingCandidate loser = _plugins[offer.Group.Plugin];
                    if (loser != winner
                        && loser.Obstacle is null
                        && Users(name).Exists(u => u.Unit != offer.Group.Plugin && u.Written.CanBeServedBy(offer.Instruction.Signature)))
                    {
                        conflicts.Add(new(owner.Instruction.Signature.Name, winner.Id, loser.Id)
                        {
                            IsDeclared = winner.BuildsOn.Contains(loser.Id),
                        });
                    }
                }
            }

            return conflicts.ToImmutable();
        }

        private InstructionBinding Instruction(int unit, int index, ExtensionImport import)
        {
            string? importer = unit == Game ? null : _plugins[unit].Id;
            string name = import.Signature.Name;
            var notes = ImmutableArray.CreateBuilder<Diagnostic>();
            bool owned = _owners.TryGetValue(name, out Offer owner);
            bool self = owned && owner.Group.Plugin == unit;
            bool fits = owned && !self && import.Signature.CanBeServedBy(owner.Instruction.Signature);
            var severity = fits ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning;
            List<Offer> offers = _offers.GetValueOrDefault(name) ?? [];

            if (self)
            {
                notes.Add(BindingProblems.Self(severity, name, _plugins[unit].Id));
            }
            else if (owned && !fits)
            {
                notes.Add(BindingProblems.OwnerDoesNotFit(
                    severity, name, _plugins[owner.Group.Plugin].Id, importer, Written(import), Written(owner.Instruction)));
            }
            else
            {
                // Everyone when nothing owns the name, otherwise those that come before the owner.
                foreach (Offer offer in offers)
                {
                    if (owned && offer.Group.Plugin >= owner.Group.Plugin)
                    {
                        break;
                    }

                    if (offer.Group.Plugin != unit)
                    {
                        notes.Add(PassedOver(severity, unit, import, offer, owned ? owner : null));
                    }
                }

                if (!owned && notes.Count == 0)
                {
                    notes.Add(offers.Exists(o => o.Group.Plugin == unit)
                        ? BindingProblems.Self(severity, name, _plugins[unit].Id)
                        : BindingProblems.NobodyOffers(severity, name));
                }
            }

            return new(
                importer,
                index,
                import,
                fits ? _plugins[owner.Group.Plugin].Id : null,
                fits ? owner.Instruction.Handler : null,
                notes.ToImmutable());
        }

        /// <summary>Why the plugin of <paramref name="offer"/> did not get the instruction that a unit imports.</summary>
        private Diagnostic PassedOver(DiagnosticSeverity severity, int unit, ExtensionImport import, Offer offer, Offer? owner)
        {
            Group group = offer.Group;
            string name = import.Signature.Name;
            string plugin = _plugins[group.Plugin].Id;
            if (_plugins[group.Plugin].Obstacle is not null)
            {
                return BindingProblems.CannotRunHere(severity, name, plugin);
            }

            if (!import.Signature.CanBeServedBy(offer.Instruction.Signature))
            {
                return BindingProblems.DoesNotFit(
                    severity, name, plugin, unit == Game ? null : _plugins[unit].Id, Written(import), Written(offer.Instruction));
            }

            // Only what stood in the way while the name was still free explains who got it.
            int decided = owner?.Claim ?? int.MaxValue;
            Misfit? misfit = group.Misfits.Find(m => m.Unit == unit && m.Claims <= decided);
            if (misfit is not null)
            {
                return MemberDoesNotFit(severity, name, misfit);
            }

            if (group.Blocked is { } blocked && blocked.Claims <= decided && !Same(blocked.Member, name))
            {
                return BlockedBy(severity, name, group, blocked);
            }

            misfit = group.Misfits.Find(m => m.Claims <= decided);
            return misfit is not null
                ? MemberDoesNotFit(severity, name, misfit)
                : DecidedEarlier(severity, name, unit, group.Plugin, owner!.Value.Group.Plugin);
        }

        /// <summary>
        /// Advice that holds: what has to be switched off or moved so that a plugin gets an instruction is found by
        /// binding again that way.
        /// </summary>
        private Diagnostic DecidedEarlier(DiagnosticSeverity severity, string name, int unit, int plugin, int owner)
        {
            var off = new List<int> { owner };
            while (true)
            {
                if (!TryOwnerOf(name, [.. Enumerable.Range(0, _plugins.Count).Where(i => !off.Contains(i))], out int? next))
                {
                    return BindingProblems.DecidedUnexplored(severity, name, _plugins[plugin].Id, _plugins[owner].Id);
                }

                if (next == plugin)
                {
                    return BindingProblems.DecidedEarlier(severity, name, _plugins[plugin].Id, [.. off.Select(i => _plugins[i].Id)]);
                }

                if (next is not { } other || other == unit)
                {
                    break;
                }

                off.Add(other);
            }

            var moved = Enumerable.Range(0, _plugins.Count).Where(i => i != plugin).ToList();
            moved.Insert(moved.IndexOf(owner), plugin);
            return TryOwnerOf(name, moved, out int? then)
                ? BindingProblems.DecidedForGood(severity, name, _plugins[plugin].Id, _plugins[owner].Id, movingHelps: then == plugin)
                : BindingProblems.DecidedUnexplored(severity, name, _plugins[plugin].Id, _plugins[owner].Id);
        }

        /// <summary>Who would get an instruction if only these plugins were enabled, in this order.</summary>
        private bool TryOwnerOf(string name, List<int> order, out int? owner)
        {
            // Many instructions lead to the same trial, and a trial answers for all of them.
            string key = string.Join(',', order);
            owner = null;
            if (!_trials.TryGetValue(key, out Binding? trial))
            {
                // A report is made whenever a game is loaded, so only so much is spent on advice.
                long cost = order.Sum(i => (long)_plugins[i].Instructions.Length + _plugins[i].Imports.Length) + _gameImports.Length;
                if (cost > _adviceBudget)
                {
                    return false;
                }

                _adviceBudget -= cost;
                trial = new Binding(_gameImports, [.. order.Select(i => _plugins[i])]);
                trial.Run();
                _trials.Add(key, trial);
            }

            owner = trial._owners.TryGetValue(name, out Offer offer) ? order[offer.Group.Plugin] : null;
            return true;
        }

        private Diagnostic MemberDoesNotFit(DiagnosticSeverity severity, string name, Misfit misfit) =>
            BindingProblems.MemberDoesNotFit(
                severity,
                name,
                _plugins[misfit.Plugin].Id,
                misfit.Member.Signature.Name,
                misfit.Unit == Game ? null : _plugins[misfit.Unit].Id,
                Written(misfit.Import),
                Written(misfit.Member));

        private Diagnostic BlockedBy(DiagnosticSeverity severity, string name, Group group, Blocked blocked) =>
            BindingProblems.Blocked(
                severity,
                name,
                _plugins[group.Plugin].Id,
                blocked.Member,
                _plugins[blocked.Owner].Id,
                ownerGoesFirst: blocked.Owner < group.Plugin);

        private PluginBinding Plugin(int index)
        {
            BindingCandidate plugin = _plugins[index];
            if (plugin.Obstacle is { } obstacle)
            {
                return new(plugin.Id, PluginBindingState.LeftOut, [], [obstacle]);
            }

            var serves = ImmutableArray.CreateBuilder<string>();
            var notes = ImmutableArray.CreateBuilder<Diagnostic>();
            foreach (PluginInstruction instruction in plugin.Instructions)
            {
                if (_owners.TryGetValue(instruction.Signature.Name, out Offer owner)
                    && ReferenceEquals(owner.Instruction, instruction)
                    && owner.Group.Plugin == index)
                {
                    serves.Add(instruction.Signature.Name);
                }
            }

            foreach (Group group in _groups[index])
            {
                if (group.Claimed)
                {
                    continue;
                }

                if (group.Blocked is { } blocked)
                {
                    notes.Add(BlockedBy(DiagnosticSeverity.Info, blocked.Needed, group, blocked));
                }
                else if (group.Misfits.Count > 0)
                {
                    Misfit misfit = group.Misfits[0];
                    notes.Add(Same(misfit.Needed, misfit.Member.Signature.Name)
                        ? BindingProblems.DoesNotFit(
                            DiagnosticSeverity.Info,
                            misfit.Needed,
                            plugin.Id,
                            misfit.Unit == Game ? null : _plugins[misfit.Unit].Id,
                            Written(misfit.Import),
                            Written(misfit.Member))
                        : MemberDoesNotFit(DiagnosticSeverity.Info, misfit.Needed, misfit));
                }
                else if (ServedBefore(group) is var (name, owner))
                {
                    notes.Add(BindingProblems.AlreadyServed(DiagnosticSeverity.Info, name, plugin.Id, _plugins[owner].Id));
                }
            }

            return new(
                plugin.Id,
                _joined[index] ? PluginBindingState.Linked : PluginBindingState.NotNeeded,
                serves.ToImmutable(),
                notes.ToImmutable());
        }

        /// <summary>
        /// The first instruction of a group that somebody uses and that an earlier plugin serves, so that the order
        /// of the two decides who runs it.
        /// </summary>
        private (string Name, int Owner)? ServedBefore(Group group)
        {
            foreach (PluginInstruction member in group.Members)
            {
                string name = member.Signature.Name;
                if (!_owners.TryGetValue(name, out Offer owner) || owner.Group.Plugin >= group.Plugin)
                {
                    continue;
                }

                foreach ((int unit, ExtensionSignature written) in Users(name))
                {
                    if (unit != group.Plugin && written.CanBeServedBy(member.Signature))
                    {
                        return (name, owner.Group.Plugin);
                    }
                }
            }

            return null;
        }

        /// <summary>How the game and the linked plugins write a name that they import.</summary>
        private List<(int Unit, ExtensionSignature Written)> Users(string name)
        {
            if (_users is null)
            {
                _users = new(StringComparer.OrdinalIgnoreCase);
                for (int unit = Game; unit < _plugins.Count; unit++)
                {
                    if (unit != Game && !_joined[unit])
                    {
                        continue;
                    }

                    foreach (ExtensionImport import in ImportsOf(unit))
                    {
                        if (!_users.TryGetValue(import.Signature.Name, out List<(int, ExtensionSignature)>? users))
                        {
                            _users.Add(import.Signature.Name, users = []);
                        }

                        users.Add((unit, import.Signature));
                    }
                }
            }

            return _users.GetValueOrDefault(name) ?? [];
        }

        private static bool Same(string first, string second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        private static string Written(ExtensionImport import) =>
            new ExtensionDeclaration(import.Signature, import.IsForm, default, null).DeclaredForm;

        private static string Written(PluginInstruction instruction) =>
            new ExtensionDeclaration(instruction.Signature, instruction.IsForm, default, null).DeclaredForm;
    }
}
