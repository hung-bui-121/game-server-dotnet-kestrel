extern alias sdk;

using Google.Protobuf;
using sdk::GameServer.Client;
using Shouldly;
using SdkCore = sdk::GameServer.Protocol.Core.V1;
using SdkIdentity = sdk::GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 022 T014 (FG-033, FR-001..FR-007, SC-001): the section store raises <c>SectionChanged</c> for every change (removals and
/// same-player keeps included), applies a login or a clear as one batch before the first event, raises <c>AvailabilityChanged</c>
/// per changed mark and <c>SectionsReset</c> once last; a read model kept only from the events equals the store.
/// </summary>
public sealed class SectionStoreEventTests : IAsyncLifetime
{
    private const string Wallet = "wallet";
    private const string Inventory = "inventory";
    private const string Profile = "profile";

    private SdkHarness _harness = null!;

    public async ValueTask InitializeAsync() => _harness = await SdkHarness.StartAsync();

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private static SdkCore.Section Section(string id, long rev) => new() { Id = id, Rev = rev, Payload = ByteString.CopyFromUtf8(id + rev) };

    private static SdkCore.UnavailableSection Mark(string id, string code = ErrorCodes.AggregateVersionAhead) =>
        new() { Id = id, Code = code, CodeNumber = code == ErrorCodes.AggregateVersionAhead ? 24 : 25 };

    private static List<(string Id, long Rev, string Payload)> Contents(SectionStore store) =>
        [.. store.All.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => (s.Id, s.Rev, s.Payload.ToBase64()))];

    // ---- store level (the batch the client applies) ----

    [Fact]
    public void A_same_player_login_that_drops_a_section_raises_SectionChanged_with_the_section_absent()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section(Wallet, 1), Section("chests", 1)], [], samePlayer: false);
        var log = new EventLog(store);
        var heldInHandler = new List<(string Id, bool Held)>();
        store.SectionChanged += id => heldInHandler.Add((id, store.TryGet(id, out _)));

        store.ApplyLogin([Section(Wallet, 2)], [], samePlayer: true);

        log.Events.ShouldBe(["S:chests", "S:wallet", "R:removed=chests;kept=;playerChanged=False"]);
        heldInHandler.ShouldBe([("chests", false), (Wallet, true)]);
        store.RevOf(Wallet).ShouldBe(2);
        store.TryGet("chests", out _).ShouldBeFalse();
    }

    [Fact]
    public void A_kept_unavailable_section_raises_SectionChanged_once_with_its_last_copy_and_a_listed_section_never_held_only_its_mark()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section(Wallet, 1), Section("chests", 3)], [], samePlayer: false);
        var log = new EventLog(store);
        var revInHandler = new List<(string Id, long Rev)>();
        store.SectionChanged += id => revInHandler.Add((id, store.RevOf(id)));

        store.ApplyLogin([Section(Wallet, 2)], [Mark("chests"), Mark("rewards")], samePlayer: true);

        log.Events.ShouldBe(["S:wallet", "S:chests", "A:chests", "A:rewards", "R:removed=;kept=chests;playerChanged=False"]);
        revInHandler.ShouldBe([(Wallet, 2L), ("chests", 3L)], "the kept copy is unchanged");
        store.TryGet("rewards", out _).ShouldBeFalse("nothing to keep for a section the store never held");
        store.IsUnavailable("rewards").ShouldBeTrue();
    }

    [Fact]
    public void Every_handler_of_a_login_sees_the_whole_login_and_events_follow_the_batch_order()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("a", 1), Section("b", 1), Section("c", 1), Section("d", 1)], [Mark("x")], samePlayer: false);
        var log = new EventLog(store);
        var seen = new List<string>();
        void Check(string id) =>
            seen.Add($"a{store.RevOf("a")} b{store.RevOf("b")} c{store.RevOf("c")} d{store.RevOf("d")} " +
                     $"bMark={store.IsUnavailable("b")} xMark={store.IsUnavailable("x")}");
        store.SectionChanged += Check;
        store.AvailabilityChanged += Check;

        // Wire order c, a: the carried sections raise in that order, after the removed one and before the kept one.
        store.ApplyLogin([Section("c", 2), Section("a", 2)], [Mark("b")], samePlayer: true);

        log.Events.ShouldBe(["S:d", "S:c", "S:a", "S:b", "A:b", "A:x", "R:removed=d;kept=b;playerChanged=False"]);
        seen.Distinct().Count().ShouldBe(1, "every handler reads the complete login: " + string.Join(" | ", seen));
        seen[0].ShouldEndWith("a2 b1 c2 d0 bMark=True xMark=False");
    }

    [Fact]
    public void Another_players_login_raises_each_changed_id_once_and_an_unchanged_mark_raises_nothing()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("a", 1), Section("b", 1)], [Mark("m")], samePlayer: false);
        var log = new EventLog(store);

        store.ApplyLogin([Section("b", 5)], [Mark("m"), Mark("n", ErrorCodes.AggregateUnreadable)], samePlayer: false);

        log.Events.ShouldBe(["S:a", "S:b", "A:n", "R:removed=a;kept=;playerChanged=True"]);
        store.RevOf("b").ShouldBe(5);
        store.IsUnavailable("m").ShouldBeTrue();
    }

    [Fact]
    public void A_login_never_moves_a_kept_copy_back_in_time()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("a", 7)], [], samePlayer: false);
        var log = new EventLog(store);

        store.ApplyLogin([Section("a", 3)], [Mark("a")], samePlayer: true);

        store.RevOf("a").ShouldBe(7);
        log.Events.ShouldBe(["S:a", "A:a", "R:removed=;kept=a;playerChanged=False"]);
    }

    [Fact]
    public void Clear_raises_every_removal_every_dropped_mark_and_one_reset()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("b", 1), Section("a", 1)], [Mark("c"), Mark("a")], samePlayer: false);
        var log = new EventLog(store);

        store.Clear();

        log.Events.ShouldBe(["S:a", "S:b", "A:a", "A:c", "R:removed=a,b;kept=;playerChanged=True"]);
        store.All.ShouldBeEmpty();
        store.Unavailable.ShouldBeEmpty();
        store.IsKnown(Wallet).ShouldBeTrue("registered tables stay");

        log.Events.Clear();
        store.Clear();
        log.Events.ShouldBe(["R:removed=;kept=;playerChanged=True"], "an empty store still raises the reset");
    }

    [Fact]
    public void A_throwing_handler_is_reported_and_the_other_handlers_and_events_still_run()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("a", 1), Section("b", 1)], [], samePlayer: false);
        var failures = new List<Exception>();
        store.HandlerFailed += failures.Add;
        store.SectionChanged += _ => throw new InvalidOperationException("game bug");
        store.SectionsReset += _ => throw new InvalidOperationException("game bug in reset");
        var log = new EventLog(store);

        store.ApplyLogin([Section("c", 1)], [], samePlayer: true);

        log.Events.ShouldBe(["S:a", "S:b", "S:c", "R:removed=a,b;kept=;playerChanged=False"]);
        failures.Count.ShouldBe(4);
        Contents(store).ShouldBe([("c", 1L, Section("c", 1).Payload.ToBase64())]);
    }

    [Fact]
    public void A_clear_from_a_handler_raises_its_own_batch_at_once_and_the_outer_batch_continues()
    {
        var store = new SectionStore();
        store.ApplyLogin([Section("a", 1), Section("b", 1)], [], samePlayer: false);
        var log = new EventLog(store);
        var nested = false;
        var heldC = new List<bool>();
        store.SectionChanged += id =>
        {
            heldC.Add(store.TryGet("c", out _));
            if (!nested)
            {
                nested = true;
                store.Clear();
            }
        };

        store.ApplyLogin([Section("c", 1)], [], samePlayer: false);

        log.Events.ShouldBe(
        [
            "S:a",
            "S:c", "R:removed=c;kept=;playerChanged=True",
            "S:b", "S:c", "R:removed=a,b;kept=;playerChanged=True",
        ]);
        heldC.ShouldBe([true, false, false, false], "handlers read the current store, emptied by the nested clear");
        store.All.ShouldBeEmpty();
    }

    // ---- client level ----

    [Fact]
    public async Task Logout_raises_removals_and_one_reset_with_the_session_already_cleared()
    {
        var (client, _, _) = _harness.NewClient();
        var (localId, secret) = SdkHarness.NewDevice();
        await client.LoginGuestAsync(localId, secret);
        var held = client.Sections.All.Select(s => s.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        held.ShouldContain(Wallet);
        var resets = new List<SectionStoreReset>();
        var sessionInHandler = new List<bool>();
        client.Sections.SectionsReset += resets.Add;
        client.Sections.SectionChanged += _ => sessionInHandler.Add(client.HasSession);

        await client.LogoutAsync();

        resets.Count.ShouldBe(1);
        resets[0].Removed.ShouldBe(held);
        resets[0].Kept.ShouldBeEmpty();
        resets[0].PlayerChanged.ShouldBeTrue();
        sessionInHandler.Count.ShouldBe(held.Count);
        sessionInHandler.ShouldAllBe(has => !has);
    }

    [Fact]
    public async Task A_committed_deletion_raises_removals_and_one_reset()
    {
        var (client, _, _) = _harness.NewClient();
        var (localId, secret) = SdkHarness.NewDevice();
        await client.LoginGuestAsync(localId, secret);
        var held = client.Sections.All.Select(s => s.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        var resets = new List<SectionStoreReset>();
        client.Sections.SectionsReset += resets.Add;

        (await client.RequestAccountDeletionAsync()).IsOk.ShouldBeTrue();

        resets.Count.ShouldBe(1);
        resets[0].Removed.ShouldBe(held);
        client.Sections.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_login_raises_nothing_and_keeps_the_previous_sections()
    {
        var (client, transport, _) = _harness.NewClient();
        var (localId, secret) = SdkHarness.NewDevice();
        await client.LoginGuestAsync(localId, secret);
        var before = Contents(client.Sections);
        var log = new EventLog(client.Sections);
        transport.Before = (request, _) =>
            request.Url.AbsolutePath.TrimStart('/') == GameServerClient.LoginRoute ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true) : null;

        (await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret))).Error.Code.ShouldBe(ErrorCodes.ConcurrentUpdate);

        transport.Before = null;
        transport.After = (request, _, response) =>
            request.Url.AbsolutePath.TrimStart('/') == GameServerClient.LoginRoute ? throw new TransportException("lost") : response;
        (await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret))).Error.Code.ShouldBe(ErrorCodes.NetworkError);

        log.Events.ShouldBeEmpty();
        Contents(client.Sections).ShouldBe(before);
    }

    /// <summary>
    /// FR-007 / SC-001: a read model kept only from <c>SectionChanged</c> and zh-pvp's pattern (drop its copies before a login,
    /// <c>Load()</c> after it, refresh on <c>SectionChanged</c>) both equal the store after a same-player login with a removed,
    /// a kept and carried sections, another player's login, a logout and a deletion.
    /// </summary>
    [Fact]
    public async Task A_pure_event_read_model_and_the_reload_after_login_pattern_both_equal_the_store()
    {
        var (client, transport, _) = _harness.NewClient();
        var pure = new ReadModel(client.Sections);
        var reload = new ReadModel(client.Sections);
        async Task LoginAsync(string id, byte[] key)
        {
            reload.Drop();
            await client.LoginGuestAsync(id, key);
            reload.Load();
        }

        void ShouldMatch(string step)
        {
            var store = Contents(client.Sections);
            pure.Contents().ShouldBe(store, step + ": pure event model");
            reload.Contents().ShouldBe(store, step + ": drop + Load model");
        }

        var (localId, secret) = SdkHarness.NewDevice();
        await LoginAsync(localId, secret);
        client.Sections.TryGet(Inventory, out _).ShouldBeTrue();
        client.Sections.TryGet(Profile, out _).ShouldBeTrue();
        ShouldMatch("first login");

        // Same player: the login drops the inventory (not listed) and lists the wallet as unavailable (its copy is kept).
        transport.After = (request, _, response) =>
        {
            if (request.Url.AbsolutePath.TrimStart('/') != GameServerClient.LoginRoute)
            {
                return response;
            }

            var login = SdkIdentity.LoginResponse.Parser.ParseFrom(response.Body);
            var carried = login.Sections.Where(s => s.Id != Wallet && s.Id != Inventory).ToArray();
            login.Sections.Clear();
            login.Sections.Add(carried);
            login.UnavailableSections.Add(Mark(Wallet));
            return new TransportResponse(response.Status, response.ContentType, login.ToByteArray());
        };
        var resets = new List<SectionStoreReset>();
        client.Sections.SectionsReset += resets.Add;
        await LoginAsync(localId, secret);
        client.Sections.TryGet(Inventory, out _).ShouldBeFalse();
        client.Sections.TryGet(Wallet, out _).ShouldBeTrue();
        resets.Single().Removed.ShouldBe([Inventory]);
        resets.Single().Kept.ShouldBe([Wallet]);
        resets.Single().PlayerChanged.ShouldBeFalse();
        ShouldMatch("same-player login");

        transport.After = null;
        var (otherId, otherSecret) = SdkHarness.NewDevice();
        await LoginAsync(otherId, otherSecret);
        resets[^1].PlayerChanged.ShouldBeTrue();
        ShouldMatch("other player's login");

        await client.LogoutAsync();
        ShouldMatch("logout");

        await LoginAsync(otherId, otherSecret);
        ShouldMatch("login after logout");
        (await client.RequestAccountDeletionAsync()).IsOk.ShouldBeTrue();
        ShouldMatch("deletion");
        client.Sections.All.ShouldBeEmpty();
    }

    /// <summary>Records every store event as one line, in order.</summary>
    private sealed class EventLog
    {
        public EventLog(SectionStore store)
        {
            store.SectionChanged += id => Events.Add("S:" + id);
            store.AvailabilityChanged += id => Events.Add("A:" + id);
            store.SectionsReset += reset => Events.Add(
                $"R:removed={string.Join(",", reset.Removed)};kept={string.Join(",", reset.Kept)};playerChanged={reset.PlayerChanged}");
        }

        public List<string> Events { get; } = [];
    }

    /// <summary>Copies of every section, refreshed on <c>SectionChanged</c> (a missing section is no copy, never a default).</summary>
    private sealed class ReadModel
    {
        private readonly SectionStore _store;
        private readonly Dictionary<string, SectionState> _copies = new(StringComparer.Ordinal);

        public ReadModel(SectionStore store)
        {
            _store = store;
            store.SectionChanged += Refresh;
        }

        public void Drop() => _copies.Clear();

        public void Load()
        {
            _copies.Clear();
            foreach (var section in _store.All)
            {
                _copies[section.Id] = section;
            }
        }

        public List<(string Id, long Rev, string Payload)> Contents() =>
            [.. _copies.Values.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => (s.Id, s.Rev, s.Payload.ToBase64()))];

        private void Refresh(string id)
        {
            if (_store.TryGet(id, out var section))
            {
                _copies[id] = section;
            }
            else
            {
                _copies.Remove(id);
            }
        }
    }
}
