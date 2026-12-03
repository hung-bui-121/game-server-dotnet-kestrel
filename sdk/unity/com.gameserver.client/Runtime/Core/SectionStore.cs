#nullable enable
using System;
using System.Collections.Generic;
using Google.Protobuf;
using GameServer.Protocol.Core.V1;

namespace GameServer.Client
{
    /// <summary>One client-visible aggregate as last received (API-10).</summary>
    public sealed class SectionState
    {
        public SectionState(string id, long rev, ByteString payload)
        {
            Id = id;
            Rev = rev;
            Payload = payload;
        }

        public string Id { get; }

        public long Rev { get; }

        public ByteString Payload { get; }
    }

    /// <summary>
    /// A section the server could not send in its last answer (FG-029): <see cref="Code"/> is <c>AGGREGATE_VERSION_AHEAD</c> (a rolling
    /// deploy; a later read usually works) or <c>AGGREGATE_UNREADABLE</c>. The store keeps the last good copy of the section.
    /// </summary>
    public sealed class UnavailableSectionState
    {
        public UnavailableSectionState(string id, string code, int codeNumber)
        {
            Id = id;
            Code = code;
            CodeNumber = codeNumber;
        }

        public string Id { get; }

        public string Code { get; }

        public int CodeNumber { get; }
    }

    /// <summary>
    /// What one login or one <see cref="SectionStore.Clear"/> changed as a whole (<see cref="SectionStore.SectionsReset"/>, FG-033).
    /// </summary>
    public sealed class SectionStoreReset
    {
        public SectionStoreReset(IReadOnlyList<string> removed, IReadOnlyList<string> kept, bool playerChanged)
        {
            Removed = removed ?? throw new ArgumentNullException(nameof(removed));
            Kept = kept ?? throw new ArgumentNullException(nameof(kept));
            PlayerChanged = playerChanged;
        }

        /// <summary>Ids the store held before and no longer holds, in ordinal order.</summary>
        public IReadOnlyList<string> Removed { get; }

        /// <summary>
        /// Ids whose last good copy a same-player login kept because it lists them as unavailable (copy unchanged), in ordinal
        /// order; empty for another player's login and for <see cref="SectionStore.Clear"/>.
        /// </summary>
        public IReadOnlyList<string> Kept { get; }

        /// <summary>False only for a login of the player whose sections the store held; true for any other login and every clear.</summary>
        public bool PlayerChanged { get; }
    }

    /// <summary>
    /// Sections by aggregate id with their <c>rev</c> (SDK-03). Full updates replace a section unless they are older than what
    /// the client has; partial updates apply only on the exact next revision, otherwise the section is reported stale and the
    /// client refetches it. Sections are read through typed keys of registered tables (FG-028); ids no table knows are still
    /// stored raw and never parsed. A section the server lists as unavailable (FG-029) is marked in <see cref="Unavailable"/> and keeps
    /// its last good copy until a later answer carries it again.
    /// <para>
    /// Events (FG-033): every change of a section's presence or content raises <see cref="SectionChanged"/>, a removal included, so
    /// a read model kept only from that event equals the store. A login (applied by the client) and <see cref="Clear"/> are applied
    /// as one batch: every removal, store and mark first, then <see cref="SectionChanged"/> per changed id (removed ids in ordinal
    /// order, then the login's sections in wire order, then the kept ids in ordinal order; once per id), then
    /// <see cref="AvailabilityChanged"/> per changed mark (ordinal order), then <see cref="SectionsReset"/> once. Handlers always read
    /// the current store, which already holds the whole batch when the first event runs. A failed login changes nothing and
    /// raises nothing.
    /// </para>
    /// </summary>
    public sealed class SectionStore
    {
        private readonly Dictionary<string, SectionState> _sections = new Dictionary<string, SectionState>(StringComparer.Ordinal);
        private readonly Dictionary<string, UnavailableSectionState> _unavailable = new Dictionary<string, UnavailableSectionState>(StringComparer.Ordinal);
        private readonly Dictionary<string, SectionKey> _keys = new Dictionary<string, SectionKey>(StringComparer.Ordinal);

        /// <summary>Creates an empty store that knows the framework sections (<see cref="FrameworkSections.Table"/>).</summary>
        public SectionStore()
        {
            Register(FrameworkSections.Table);
        }

        /// <summary>
        /// Raised after a section changed (id): stored by a snapshot, a login or a command update; removed by a login, a logout, an
        /// account deletion or <see cref="Clear"/> (then <see cref="TryGet"/> is false and <c>Get</c> returns null); or kept by a
        /// same-player login because the login lists it as unavailable (copy unchanged). Handlers must accept an absent section.
        /// </summary>
        public event Action<string>? SectionChanged;

        /// <summary>
        /// Raised when a section becomes unavailable, changes its unavailable code or becomes available again (id), including the
        /// marks dropped by <see cref="Clear"/> and by a login. A section that stays unavailable with the same code raises nothing.
        /// </summary>
        public event Action<string>? AvailabilityChanged;

        /// <summary>
        /// Raised once at the end of every login applied to the store and every <see cref="Clear"/> (logout and account deletion
        /// included), after the batch's <see cref="SectionChanged"/> and <see cref="AvailabilityChanged"/> events: the hook for a read
        /// model that reloads as a whole.
        /// </summary>
        public event Action<SectionStoreReset>? SectionsReset;

        /// <summary>
        /// A <see cref="SectionChanged"/>, <see cref="AvailabilityChanged"/> or <see cref="SectionsReset"/> handler threw; the store
        /// caught it, and the other handlers and the remaining events of the batch still ran. An exception thrown by a
        /// <see cref="HandlerFailed"/> handler itself is ignored (review r1 M2): the batch is never cut short.
        /// </summary>
        public event Action<Exception>? HandlerFailed;

        /// <summary>Sections the last answers listed as unavailable, by id; their last good copy (if any) is still in the store.</summary>
        public IReadOnlyDictionary<string, UnavailableSectionState> Unavailable => _unavailable;

        public bool IsUnavailable(string id) => _unavailable.ContainsKey(id);

        public IReadOnlyCollection<SectionState> All => _sections.Values;

        public bool TryGet(string id, out SectionState section) => _sections.TryGetValue(id, out section!);

        public long RevOf(string id) => _sections.TryGetValue(id, out var section) ? section.Rev : 0;

        /// <summary>Parses the payload of a section; null when the client does not have it.</summary>
        public T? Get<T>(string id, MessageParser<T> parser)
            where T : class, IMessage<T> =>
            _sections.TryGetValue(id, out var section) ? parser.ParseFrom(section.Payload) : null;

        /// <summary>
        /// Adds a generated table (a game's <c>GameSections.Table</c>; the framework table is registered by the constructor). Registering
        /// the same id with the same message type again does nothing; the same id with another message type throws
        /// <see cref="ArgumentException"/> and registers none of the table's keys.
        /// </summary>
        public void Register(SectionTable table)
        {
            if (table == null)
            {
                throw new ArgumentNullException(nameof(table));
            }

            foreach (var key in table.Keys)
            {
                // A generated key is a SectionKey<TMessage>: its runtime type names the message type.
                if (_keys.TryGetValue(key.Id, out var known) && known.GetType() != key.GetType())
                {
                    throw new ArgumentException(
                        $"Section '{key.Id}' is already registered as {known.GetType()} and cannot be registered as {key.GetType()}. " +
                        "Use one generated table per section id.",
                        nameof(table));
                }
            }

            foreach (var key in table.Keys)
            {
                _keys.TryAdd(key.Id, key);
            }
        }

        /// <summary>True when a registered table knows the section id.</summary>
        public bool IsKnown(string id) => _keys.ContainsKey(id);

        /// <summary>The section parsed with its key's parser; null when the client does not have it.</summary>
        public T? Get<T>(SectionKey<T> key)
            where T : class, IMessage<T>
        {
            if (key == null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            return _sections.TryGetValue(key.Id, out var section) ? key.TypedParser.ParseFrom(section.Payload) : null;
        }

        /// <summary>
        /// Reads a section without knowing its type: <see cref="SectionRead.Absent"/> (not received), <see cref="SectionRead.Unknown"/>
        /// (no registered table knows the id: kept raw, not parsed) or <see cref="SectionRead.Parsed"/> with the parsed message.
        /// </summary>
        public SectionRead TryRead(string id, out IMessage? message)
        {
            message = null;
            if (!_sections.TryGetValue(id, out var section))
            {
                return SectionRead.Absent;
            }

            if (!_keys.TryGetValue(id, out var key))
            {
                return SectionRead.Unknown;
            }

            message = key.Parser.ParseFrom(section.Payload);
            return SectionRead.Parsed;
        }

        /// <summary>
        /// Stores a snapshot section unless the client already has a newer revision (a snapshot read before a command's update can
        /// arrive after it). The section is available again; the mark is dropped after the copy is stored, so an
        /// <see cref="AvailabilityChanged"/> handler reads the new copy (T082 round 2, M1). A login is applied as one batch instead
        /// (class summary).
        /// </summary>
        public void Set(Section section)
        {
            if (!_sections.TryGetValue(section.Id, out var current) || section.Rev >= current.Rev)
            {
                Store(section.Id, section.Rev, section.Payload);
            }

            MarkAvailable(section.Id);
        }

        /// <summary>
        /// Applies a <c>SectionUpdate</c>; false when the section is now stale and must be refetched. An applied update makes the
        /// section available again, after its copy is stored.
        /// </summary>
        public bool Apply(SectionUpdate update)
        {
            _sections.TryGetValue(update.Id, out var current);
            if (update.Full)
            {
                // Retries/replays return the current aggregate (rev >= newRev); never go back in time.
                if (current == null || update.NewRev >= current.Rev)
                {
                    Store(update.Id, update.NewRev, update.Payload);
                }

                MarkAvailable(update.Id);
                return true;
            }

            if (current != null && current.Rev == update.BaseRev && update.NewRev == update.BaseRev + 1)
            {
                Store(update.Id, update.NewRev, update.Payload);
                MarkAvailable(update.Id);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Removes every section and every unavailable mark (registered tables stay) as one batch, then raises
        /// <see cref="SectionChanged"/> per removed id, <see cref="AvailabilityChanged"/> per dropped mark and <see cref="SectionsReset"/>
        /// once (<see cref="SectionStoreReset.PlayerChanged"/> true). The client calls it at logout and after a committed deletion.
        /// </summary>
        public void Clear() => ApplyBatch(Array.Empty<Section>(), Array.Empty<UnavailableSection>(), samePlayer: false);

        /// <summary>
        /// Applies a login answer as one batch (FG-029, FG-033). A login of the player whose sections the store holds
        /// (<paramref name="samePlayer"/>) keeps the last good copy of each section it lists as unavailable and removes every other
        /// section; any other login starts from an empty store. The login's sections are then stored (never older than a kept copy)
        /// and the marks become exactly the listed ones. Events run after the last change (class summary).
        /// </summary>
        internal void ApplyLogin(IEnumerable<Section> sections, IEnumerable<UnavailableSection> unavailable, bool samePlayer) =>
            ApplyBatch(sections, unavailable, samePlayer);

        /// <summary>Marks the sections an answer lists in <c>unavailable_sections</c>; the last good copy of each stays.</summary>
        internal void MarkUnavailable(IEnumerable<UnavailableSection> sections)
        {
            foreach (var section in sections)
            {
                var known = _unavailable.TryGetValue(section.Id, out var current);
                _unavailable[section.Id] = new UnavailableSectionState(section.Id, section.Code, section.CodeNumber);
                if (!known || current!.Code != section.Code)
                {
                    Raise(AvailabilityChanged, section.Id);
                }
            }
        }

        private void MarkAvailable(string id)
        {
            if (_unavailable.Remove(id))
            {
                Raise(AvailabilityChanged, id);
            }
        }

        private void Store(string id, long rev, ByteString payload)
        {
            _sections[id] = new SectionState(id, rev, payload);
            Raise(SectionChanged, id);
        }

        private void ApplyBatch(IEnumerable<Section> sections, IEnumerable<UnavailableSection> unavailable, bool samePlayer)
        {
            var listed = new List<UnavailableSection>(unavailable);
            var listedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mark in listed)
            {
                listedIds.Add(mark.Id);
            }

            var before = new List<string>(_sections.Keys);
            var marksBefore = new Dictionary<string, UnavailableSectionState>(_unavailable, StringComparer.Ordinal);

            // 1. Every change of the batch, without any event.
            foreach (var id in before)
            {
                if (!samePlayer || !listedIds.Contains(id))
                {
                    _sections.Remove(id);
                }
            }

            var carried = new List<string>();
            var carriedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in sections)
            {
                // The rule of Set: a login never moves a kept copy back in time.
                if (!_sections.TryGetValue(section.Id, out var current) || section.Rev >= current.Rev)
                {
                    _sections[section.Id] = new SectionState(section.Id, section.Rev, section.Payload);
                    if (carriedIds.Add(section.Id))
                    {
                        carried.Add(section.Id);
                    }
                }
            }

            _unavailable.Clear();
            foreach (var mark in listed)
            {
                _unavailable[mark.Id] = new UnavailableSectionState(mark.Id, mark.Code, mark.CodeNumber);
            }

            // 2. Every event, computed before the first handler runs (a handler may change the store again).
            var removed = new List<string>();
            var kept = new List<string>();
            foreach (var id in before)
            {
                if (!_sections.ContainsKey(id))
                {
                    removed.Add(id);
                }
                else if (!carriedIds.Contains(id))
                {
                    kept.Add(id);
                }
            }

            removed.Sort(StringComparer.Ordinal);
            kept.Sort(StringComparer.Ordinal);
            var changedMarks = ChangedMarks(marksBefore, _unavailable);

            // 3. Raise: removed, carried, kept; then the marks; then the reset.
            RaiseEach(SectionChanged, removed);
            RaiseEach(SectionChanged, carried);
            RaiseEach(SectionChanged, kept);
            RaiseEach(AvailabilityChanged, changedMarks);
            Raise(SectionsReset, new SectionStoreReset(removed, kept, !samePlayer));
        }

        /// <summary>Ids whose mark appeared, disappeared or changed its code, in ordinal order (T082 M2: an unchanged mark raises nothing).</summary>
        private static List<string> ChangedMarks(
            Dictionary<string, UnavailableSectionState> before,
            Dictionary<string, UnavailableSectionState> after)
        {
            var changed = new List<string>();
            foreach (var pair in before)
            {
                if (!after.ContainsKey(pair.Key))
                {
                    changed.Add(pair.Key);
                }
            }

            foreach (var pair in after)
            {
                if (!before.TryGetValue(pair.Key, out var old) || old.Code != pair.Value.Code)
                {
                    changed.Add(pair.Key);
                }
            }

            changed.Sort(StringComparer.Ordinal);
            return changed;
        }

        private void RaiseEach(Action<string>? handler, List<string> ids)
        {
            foreach (var id in ids)
            {
                Raise(handler, id);
            }
        }

        private void Raise<T>(Action<T>? handler, T argument)
        {
            if (handler == null)
            {
                return;
            }

            foreach (var single in handler.GetInvocationList())
            {
                try
                {
                    ((Action<T>)single)(argument);
                }
#pragma warning disable CA1031 // Game handlers must not break applying server state.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ReportHandlerFailure(ex);
                }
            }
        }

        /// <summary>Each <see cref="HandlerFailed"/> handler on its own; one that throws is ignored (review r1 M2).</summary>
        private void ReportHandlerFailure(Exception failure)
        {
            var handler = HandlerFailed;
            if (handler == null)
            {
                return;
            }

            foreach (var single in handler.GetInvocationList())
            {
                try
                {
                    ((Action<Exception>)single)(failure);
                }
#pragma warning disable CA1031 // A failing error handler must not break applying server state either.
                catch (Exception)
#pragma warning restore CA1031
                {
                    // Ignored: there is nobody left to report it to.
                }
            }
        }
    }
}
