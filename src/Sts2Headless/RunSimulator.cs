using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Headless;

/// <summary>
/// Synchronization context that executes continuations inline immediately.
/// Task.Yield() posts to SynchronizationContext.Current — by executing inline,
/// the yield becomes a no-op and the entire async chain runs synchronously.
/// Uses a recursion guard to queue nested posts and drain them after.
/// </summary>
internal class InlineSynchronizationContext : SynchronizationContext
{
    private readonly Queue<(SendOrPostCallback, object?)> _queue = new();
    private bool _executing;

    /// <summary>
    /// Drop callbacks left over from a run that was torn down. Without this the
    /// previous run's continuations execute inside the next one, which made an
    /// otherwise identical seed diverge after a reset.
    /// </summary>
    public void Clear()
    {
        _queue.Clear();
        _executing = false;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        if (_executing)
        {
            _queue.Enqueue((d, state));
            return;
        }
        // removed debug log

        // Execute inline immediately, then drain any nested posts
        _executing = true;
        try
        {
            d(state);
            // Drain any callbacks that were queued during execution
            while (_queue.Count > 0)
            {
                var (cb, st) = _queue.Dequeue();
                cb(st);
            }
        }
        finally
        {
            _executing = false;
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        d(state);
    }

    public void Pump()
    {
        // Drain any remaining queued callbacks
        while (_queue.Count > 0)
        {
            var (cb, st) = _queue.Dequeue();
            _executing = true;
            try { cb(st); }
            finally { _executing = false; }
        }
    }
}

/// <summary>
/// Bilingual localization lookup — loads eng/zhs JSON files for display names.
/// </summary>
internal class LocLookup
{
    private readonly Dictionary<string, Dictionary<string, string>> _eng = new();
    private readonly Dictionary<string, Dictionary<string, string>> _zhs = new();

    public LocLookup()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..");
        Load(Path.Combine(baseDir, "localization_eng"), _eng);
        Load(Path.Combine(baseDir, "localization_zhs"), _zhs);
    }

    private static void Load(string dir, Dictionary<string, Dictionary<string, string>> target)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
                if (data != null) target[name] = data;
            }
            catch { }
        }
    }

    /// <summary>Get bilingual name: "English / 中文" or just the key if not found.</summary>
    public string Name(string table, string key)
    {
        var en = _eng.GetValueOrDefault(table)?.GetValueOrDefault(key);
        var zh = _zhs.GetValueOrDefault(table)?.GetValueOrDefault(key);
        if (en != null && zh != null && en != zh) return $"{en} / {zh}";
        return en ?? zh ?? key;
    }

    public string? En(string table, string key) => _eng.GetValueOrDefault(table)?.GetValueOrDefault(key);
    public string? Zh(string table, string key) => _zhs.GetValueOrDefault(table)?.GetValueOrDefault(key);

    /// <summary>Strip BBCode tags like [gold], [/blue], [b], [sine], etc.</summary>
    private static string StripBBCode(string text)
    {
        return System.Text.RegularExpressions.Regex.Replace(text, @"\[/?[a-zA-Z_][a-zA-Z0-9_=]*\]", "");
    }

    /// <summary>Language for JSON output: "en" or "zh". Default: "en".</summary>
    public string Lang { get; set; } = "en";

    /// <summary>Return localized string for JSON output based on Lang setting.</summary>
    public string Bilingual(string table, string key)
    {
        if (Lang == "zh")
        {
            var zh = _zhs.GetValueOrDefault(table)?.GetValueOrDefault(key);
            if (zh != null) return StripBBCode(zh);
        }
        var en = _eng.GetValueOrDefault(table)?.GetValueOrDefault(key) ?? key;
        return StripBBCode(en);
    }

    // Convenience helpers using ModelId
    public string Card(string entry) => Bilingual("cards", entry + ".title");
    public string Monster(string entry)
    {
        var key = entry + ".name";
        var result = Bilingual("monsters", key);
        // If no dedicated entry, fall back to the base segment key (e.g. DECIMILLIPEDE_SEGMENT_FRONT → DECIMILLIPEDE_SEGMENT)
        if (result == key)
        {
            var lastUnderscore = entry.LastIndexOf('_');
            if (lastUnderscore > 0)
            {
                var baseEntry = entry[..lastUnderscore];
                var baseKey = baseEntry + ".name";
                var baseResult = Bilingual("monsters", baseKey);
                if (baseResult != baseKey) return baseResult;
            }
        }
        return result;
    }
    public string Relic(string entry) => Bilingual("relics", entry + ".title");
    public string Potion(string entry) => Bilingual("potions", entry + ".title");
    public string Power(string entry) => Bilingual("powers", entry + ".title");
    public string Event(string entry) => Bilingual("events", entry + ".title");
    public string Act(string entry) => Bilingual("acts", entry + ".title");

    /// <summary>Resolve a full loc key like "TABLE.KEY.SUB" by searching all tables.</summary>
    public string BilingualFromKey(string locKey)
    {
        if (Lang == "zh")
        {
            foreach (var tableName in _zhs.Keys)
            {
                var zh = _zhs.GetValueOrDefault(tableName)?.GetValueOrDefault(locKey);
                if (zh != null) return zh;
            }
        }
        foreach (var tableName in _eng.Keys)
        {
            var en = _eng.GetValueOrDefault(tableName)?.GetValueOrDefault(locKey);
            if (en != null) return en;
        }
        return locKey;
    }

    public bool IsLoaded => _eng.Count > 0;
}

/// <summary>
/// Full run simulator — manages the game lifecycle from character selection
/// through map navigation, combat, events, rest sites, shops, and act transitions.
/// Drives the engine forward until it hits a "decision point" requiring external input.
/// </summary>
public class RunSimulator
{
    private static int? _expectedSaveSchemaVersion;
    private static bool _expectedSaveSchemaVersionReady;
    private static readonly object _expectedSaveSchemaVersionLock = new();

    private RunState? _runState;
    private static bool _modelDbInitialized;
    private static readonly InlineSynchronizationContext _syncCtx = new();
    private readonly ManualResetEventSlim _turnStarted = new(false);
    private readonly ManualResetEventSlim _combatEnded = new(false);
    private static readonly LocLookup _loc = new();
    private bool _eventOptionChosen;
    private static bool _combatHooksInstalled;
    private static bool _selectorInstalled;
    private int _lastEventOptionCount;

    // Pending rewards for card selection (populated after combat, before proceeding)
    private List<Reward>? _pendingRewards;
    private CardReward? _pendingCardReward;
    // Card rewards still to be shown after the current one. A fight can drop
    // several (Prayer Wheel, White Star); only the first used to be presented
    // and the rest were silently lost.
    private readonly Queue<CardReward> _queuedCardRewards = new();
    // "Special" card rewards: one named card handed over after a fight (seen as
    // ordinary class cards after normal fights, 20 times in 60 games). The game
    // lets the player leave it, so it is a take-or-leave decision, shown as a
    // one-card card_reward. This host used to drop them.
    private MegaCrit.Sts2.Core.Rewards.SpecialCardReward? _pendingSpecialReward;
    private readonly Queue<MegaCrit.Sts2.Core.Rewards.SpecialCardReward> _queuedSpecialRewards = new();
    // Reward kinds this host met and has no way to present (reported on the
    // next card_reward / map state so a client can see it happen).
    private readonly List<string> _droppedRewardTypes = new();
    // Potion rewards that arrived with every slot full. The game's reward screen
    // lets the player discard a held potion and then take the new one (or leave
    // it); auto-collecting, as this host did, silently dropped the reward.
    private readonly List<MegaCrit.Sts2.Core.Rewards.PotionReward> _pendingPotionRewards = new();
    // Opt-in (STS2_POTION_REWARD_DECISIONS=1): a client that does not know the
    // `potion_reward` decision keeps the old auto-collect behaviour unchanged.
    // The same question raised from inside an event (or anything else that
    // offers rewards through the game's own reward set): the task offering the
    // reward blocks on this until the client answers, exactly as an event card
    // reward does on the card selector.
    private ManualResetEventSlim? _potionWait;
    private MegaCrit.Sts2.Core.Rewards.PotionReward? _offeredPotion;
    private volatile bool _potionTake;
    private static RunSimulator? _current;
    private readonly int _mainThreadId = Environment.CurrentManagedThreadId;
    private static readonly bool PotionRewardDecisions =
        Environment.GetEnvironmentVariable("STS2_REWARD_DECISIONS") == "1"
        || Environment.GetEnvironmentVariable("STS2_POTION_REWARD_DECISIONS") == "1";
    // Relic rewards under the same switch: the game lets the player leave a
    // relic, so it is a take-or-leave decision (`relic_reward`) after a fight,
    // from an event's reward set, and at a treasure chest. Gold from the same
    // reward list is collected only AFTER the relics are answered, so a gold
    // bonus that arrives with them (Bowler Hat) applies to it.
    private readonly List<MegaCrit.Sts2.Core.Rewards.RelicReward> _pendingRelicRewards = new();
    private readonly List<Reward> _deferredGold = new();
    private MegaCrit.Sts2.Core.Rewards.RelicReward? _offeredRelic;
    private bool _treasureRelicPending;
    // The Crystal Sphere event is a minigame on its own screen: a grid of covered
    // tiles, a number of "divinations", and two tools (one tile, or a 3x3 block).
    // There is no screen headless, so opening it threw and the event's options
    // charged their price and did nothing. The game's own model plays the whole
    // thing; the screen only forwards clicks. So the open call is intercepted,
    // the model kept here, and the client clicks through `sphere_click`.
    private static volatile MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame? _sphere;
    private static bool SphereOpen => _sphere != null && _sphere.DivinationCount > 0;
    internal static void SphereOpened(
        MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame game) => _sphere = game;
    private volatile bool _rewardWaitsAbandoned;
    private bool _rewardsProcessed;
    private int _goldBeforeCombat;
    private int _lastKnownHp;
    private readonly HeadlessCardSelector _cardSelector = new();
    // Pending bundle selection (Scroll Boxes: pick 1 of N packs)
    private IReadOnlyList<IReadOnlyList<CardModel>>? _pendingBundles;
    private TaskCompletionSource<IEnumerable<CardModel>>? _pendingBundleTcs;
    // The background task a yielded selection is parked in (event option, shop
    // purchase, rest-site option). A reset must join it: InlineSynchronizationContext
    // runs continuations inline on the posting thread, so a task that resumes after
    // teardown executes *concurrently* with the main loop, which surfaced as
    // "Collection was modified" inside the next run's select_cards.
    private Task? _parkedTask;

    /// <summary>
    /// Wait for the task a yielded selection was parked in, before reading any
    /// state back out.
    ///
    /// Resolving the selector resumes that task, and because
    /// InlineSynchronizationContext runs continuations inline on the posting
    /// thread, it carries on mutating the room on a thread-pool thread while the
    /// main thread serializes it -- which threw "Collection was modified" out of
    /// EventChoiceState's options enumeration. WaitForActionExecutor does not
    /// cover this: the task is game-level code, not a queued GameAction.
    ///
    /// Returns as soon as the task parks again on a fresh prompt: at that point
    /// it is blocked, not mutating, and the new prompt is what we want to report.
    /// </summary>
    private void JoinParkedTask(int timeoutMs = 2000)
    {
        var parked = _parkedTask;
        if (parked == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!parked.IsCompleted && sw.ElapsedMilliseconds < timeoutMs)
        {
            _syncCtx.Pump();
            if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward
                || _pendingBundles != null) return;
            Thread.Sleep(2);
        }
        if (parked.IsCompleted)
        {
            _parkedTask = null;
            try { _ = parked.Exception; } catch { }
        }
        else
        {
            Log($"Parked selection task still running after {timeoutMs}ms");
        }
    }

    /// <summary>
    /// Tear down the current run and start a new one in the same process.
    ///
    /// Without this a caller must respawn the engine per episode, because a
    /// second StartRun fails with "State is already set." That costs a process
    /// spawn plus a fresh ModelDb/localisation init per run, and on macOS the
    /// churn of short-lived processes also drags XProtect in.
    /// </summary>
    public Dictionary<string, object?> ResetRun(string character, int ascension = 0,
                                                string? seed = null, string lang = "en")
    {
        // Release any prompt the old run was blocked on, then give its background
        // tasks a moment to unwind *before* tearing the run down. Skipping this
        // left an abandoned task parked on a selector; it resumed after the next
        // StartRun and ran the old run's logic against the new state, which
        // surfaced as "No pending card selection" and occasional
        // "Collection was modified" errors.
        _cardSelector.Reset();
        // Unblock an abandoned reward question, and keep the task that asked it
        // from asking again on its way out: an event that hands over three
        // potions would otherwise park its second question inside the NEXT run.
        _rewardWaitsAbandoned = true;
        _potionTake = false;
        _potionWait?.Set();
        var sphere = _sphere;
        _sphere = null;
        try { sphere?.ForceMinigameEnd(); } catch { }
        var bundleTcs = _pendingBundleTcs;
        _pendingBundleTcs = null;
        bundleTcs?.TrySetCanceled();

        var parked = _parkedTask;
        _parkedTask = null;
        if (parked != null)
        {
            for (int i = 0; i < 250 && !parked.IsCompleted; i++)
            {
                _syncCtx.Pump();
                Thread.Sleep(2);
            }
            if (parked.IsCompleted) { try { _ = parked.Exception; } catch { } }
            else Log("ResetRun: parked selection task did not unwind in 500ms");
        }

        for (int i = 0; i < 50; i++)
        {
            _syncCtx.Pump();
            if (!RunManager.Instance.ActionExecutor.IsRunning) break;
            Thread.Sleep(2);
        }
        try { RunManager.Instance.ActionExecutor.Cancel(); } catch { }
        _syncCtx.Pump();

        CleanUp();
        _syncCtx.Clear();
        _cardSelector.ClearAbandoned();
        _rewardWaitsAbandoned = false;
        _potionWait = null; _offeredPotion = null; _offeredRelic = null;

        _turnStarted.Reset();
        _combatEnded.Reset();
        _pendingBundles = null;
        _pendingRewards = null;
        _pendingCardReward = null;
        _pendingSpecialReward = null;
        _pendingRelicRewards.Clear();
        _deferredGold.Clear();
        _treasureRelicPending = false;
        _queuedSpecialRewards.Clear();
        _queuedCardRewards.Clear();
        _droppedRewardTypes.Clear();
        _pendingPotionRewards.Clear();
        _rewardsProcessed = false;
        _eventOptionChosen = false;
        _lastEventOptionCount = 0;
        _goldBeforeCombat = 0;
        _lastKnownHp = 0;

        return StartRun(character, ascension, seed, lang);
    }

    public Dictionary<string, object?> StartRun(string character, int ascension = 0, string? seed = null, string lang = "en")
    {
        try
        {
            _loc.Lang = lang;
            _current = this;
            EnsureModelDbInitialized();

            var player = CreatePlayer(character);
            if (player == null)
                return Error($"Unknown character: {character}");

            var seedStr = seed ?? "headless_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Log($"Creating RunState with seed={seedStr}");

            // Use CreateForTest which properly handles mutable copies internally
            _runState = RunState.CreateForTest(
                players: new[] { player },
                ascensionLevel: ascension,
                seed: seedStr
            );

            // Set up RunManager with test mode
            var netService = new NetSingleplayerGameService();
            RunManager.Instance.SetUpTest(_runState, netService);
            LocalContext.NetId = netService.NetId;

            // Force Neow event (blessing selection at start)
            _runState.ExtraFields.StartedWithNeow = true;

            // Generate rooms for all acts
            RunManager.Instance.GenerateRooms();
            Log("Rooms generated");

            // Launch the run
            RunManager.Instance.Launch();
            Log("Run launched");

            // Register event handlers for combat turn transitions
            // Subscribe once per process: with `reset` reusing the simulator these
            // would otherwise accumulate one handler per run.
            if (!_combatHooksInstalled)
            {
                CombatManager.Instance.TurnStarted += _ => _turnStarted.Set();
                CombatManager.Instance.CombatEnded += _ => _combatEnded.Set();
                _combatHooksInstalled = true;
            }

            // Finalize starting relics
            RunManager.Instance.FinalizeStartingRelics().GetAwaiter().GetResult();
            Log("Starting relics finalized");

            // Enter first act (generates map)
            RunManager.Instance.EnterAct(0, doTransition: false).GetAwaiter().GetResult();
            Log("Entered Act 0");

            // Register card selector for cards that need player choice
            // Register once per process. The selector instance is the same for the
            // life of the simulator, and the game rejects a second registration
            // ("A card selector is already active."), which is what blocked reuse.
            if (!_selectorInstalled)
            {
                CardSelectCmd.UseSelector(_cardSelector);
                _selectorInstalled = true;
            }
            LocPatches._bundleSimRef = this;

            // Now we should be at the map — detect decision point
            return DetectDecisionPoint();
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("StartRun failed", ex);
        }
    }

    // ─── Test/Debug commands ───

    private static readonly System.Reflection.BindingFlags NonPublic =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

    /// <summary>Get the backing List&lt;T&gt; behind an IReadOnlyList property via reflection.</summary>
    /// <summary>
    /// The player's potion slots, including empty ones. `player.Potions` only
    /// exposes the filled slots, so capacity (and whether a slot is free) is not
    /// derivable from it -- 2 slots at higher ascensions, 3 normally.
    /// </summary>
    private static System.Collections.IList? PotionSlots(Player player)
    {
        return GetBackingList<PotionModel>(player, "_potionSlots") as System.Collections.IList
            ?? GetBackingList<PotionModel?>(player, "_potionSlots") as System.Collections.IList;
    }

    private static List<T>? GetBackingList<T>(object obj, string fieldName)
    {
        var field = obj.GetType().GetField(fieldName, NonPublic);
        return field?.GetValue(obj) as List<T>;
    }

    private static void SetField(object obj, string fieldName, object? value)
    {
        var field = obj.GetType().GetField(fieldName, NonPublic);
        field?.SetValue(obj, value);
    }

    public Dictionary<string, object?> SetPlayer(Dictionary<string, System.Text.Json.JsonElement> args)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            var player = _runState.Players[0];

            if (args.TryGetValue("hp", out var hpEl) && player.Creature != null)
                SetField(player.Creature, "_currentHp", hpEl.GetInt32());
            if (args.TryGetValue("max_hp", out var mhpEl) && player.Creature != null)
                SetField(player.Creature, "_maxHp", mhpEl.GetInt32());
            if (args.TryGetValue("gold", out var goldEl))
                player.Gold = goldEl.GetInt32();

            var added = new List<RelicModel>();
            var pickupPending = new List<string>();
            var pickupSkipped = new List<string>();
            var pickupFailed = new Dictionary<string, string>();
            if (args.TryGetValue("relics", out var relicsEl))
            {
                var list = GetBackingList<RelicModel>(player, "_relics");
                if (list != null)
                {
                    list.Clear();
                    foreach (var rEl in relicsEl.EnumerateArray())
                    {
                        var id = rEl.GetString();
                        if (id == null) continue;
                        var model = ModelDb.GetById<RelicModel>(new ModelId("RELIC", id));
                        if (model == null) continue;
                        // Owner must be set, exactly as the potion path does: relics are
                        // hook listeners, and entering a room walks them via
                        // RunState.IterateHookListeners -> RunState.Contains(model),
                        // which NullRefs on an unowned relic and takes the run down
                        // with it ("No run in progress" on every later command).
                        var mutable = model.ToMutable();
                        mutable.Owner = player;
                        list.Add(mutable);
                        added.Add(mutable);
                    }
                }
            }
            // Injecting a relic into the backing list skips RelicModel.AfterObtained,
            // which is where a good share of relics do their whole job (the ones
            // that grant gold, raise max HP, add a card, enchant something). Off
            // by default so existing loadouts keep behaving as they did, and the
            // sweeps ask for it explicitly.
            // On by default. For a relic whose whole effect *is* its pickup --
            // Potion Belt's slots (PlayerCmd.GainMaxPotionCount), the max-HP and
            // gold relics -- injecting it into the backing list and skipping
            // AfterObtained hands the player a cosmetic relic, so every loadout
            // built with set_player was quietly weaker than it looked. Pass
            // trigger_pickups:false to get the old behaviour.
            bool runPickups = !args.TryGetValue("trigger_pickups", out var tpEl)
                              || tpEl.ValueKind != System.Text.Json.JsonValueKind.False;
            if (added.Count > 0 && runPickups)
            {
                foreach (var relic in added)
                {
                    // These five never return, even when pumped and given 70 s:
                    // their pickup opens a card prompt that cannot be answered
                    // while set_player is still running, so firing them wedges
                    // the engine. Skipped and reported rather than silently
                    // hung; the fix is the parked-task pattern used for events.
                    if (PickupHazards.Contains(relic.Id.Entry))
                    {
                        pickupSkipped.Add(relic.Id.Entry);
                        continue;
                    }
                    try
                    {
                        // Never block on this task. A pickup that opens a card
                        // selection (Empty Cage removes a card, Dolly's Mirror
                        // duplicates one, Astrolabe transforms three) cannot
                        // complete until someone answers the prompt, so
                        // GetResult() deadlocks until the client times out.
                        // Pump instead, and hand the pending prompt back.
                        var task = relic.AfterObtained();
                        _syncCtx.Pump();
                        for (int i = 0; i < 25 && !task.IsCompleted
                                        && !SelectionPending(); i++)
                        {
                            _syncCtx.Pump();
                            Thread.Sleep(2);
                        }
                        if (!task.IsCompleted)
                            pickupPending.Add(relic.Id.Entry);
                        else if (task.IsFaulted)
                            pickupFailed[relic.Id.Entry] =
                                task.Exception?.GetBaseException().Message ?? "faulted";
                    }
                    catch (Exception ex)
                    {
                        pickupFailed[relic.Id.Entry] = ex.Message;
                        Log($"relic pickup {relic.Id.Entry} threw: {ex.Message}");
                    }
                }
            }
            if (args.TryGetValue("deck", out var deckEl))
            {
                // Remove existing cards from RunState tracking
                foreach (var c in player.Deck.Cards.ToList())
                    _runState.RemoveCard(c);
                player.Deck.Clear(silent: true);
                // Add new cards via RunState.CreateCard (sets Owner + registers)
                foreach (var cEl in deckEl.EnumerateArray())
                {
                    var id = cEl.GetString();
                    if (id == null) continue;
                    // "BASH+" (once) or "BASH+2" (twice): replay a real deck's
                    // upgrades. Without this every injected deck is fully
                    // un-upgraded, so a loadout copied out of a real run is
                    // quietly weaker than the deck it was copied from -- and any
                    // "was this deck strong enough to win?" test built on
                    // set_player is biased toward "no" before it starts.
                    int upgrades = 0;
                    int plus = id.IndexOf('+');
                    if (plus >= 0)
                    {
                        var suffix = id.Substring(plus + 1);
                        upgrades = suffix.Length == 0 ? 1
                                 : (int.TryParse(suffix, out var lvl) ? lvl : 1);
                        id = id.Substring(0, plus);
                    }
                    var canonical = ModelDb.GetById<CardModel>(new ModelId("CARD", id));
                    if (canonical != null)
                    {
                        var card = _runState.CreateCard(canonical, player);
                        // The engine's own idiom for replicating an upgrade level
                        // (GetUpgradedInfo, and the shop-stats path): one
                        // UpgradeInternal + FinalizeUpgradeInternal per level.
                        for (int u = 0; u < upgrades && card.IsUpgradable; u++)
                        {
                            card.UpgradeInternal();
                            card.FinalizeUpgradeInternal();
                        }
                        player.Deck.AddInternal(card, silent: true);
                    }
                }
            }
            if (args.TryGetValue("potions", out var potionsEl))
            {
                var slots = GetBackingList<PotionModel>(player, "_potionSlots")
                         ?? GetBackingList<PotionModel?>(player, "_potionSlots") as System.Collections.IList;
                if (slots != null)
                {
                    for (int i = 0; i < slots.Count; i++) slots[i] = null;
                    int idx = 0;
                    foreach (var pEl in potionsEl.EnumerateArray())
                    {
                        if (idx >= slots.Count) break;
                        var id = pEl.GetString();
                        if (id != null)
                        {
                            var model = ModelDb.GetById<PotionModel>(new ModelId("POTION", id));
                            // Inject a mutable instance (not the canonical model — that throws
                            // CanonicalModelException when the game reads potion.Owner) and set its
                            // Owner, or UsePotionAction fails with "without an owner!".
                            if (model != null)
                            {
                                var mutable = model.ToMutable();
                                mutable.Owner = player;
                                slots[idx] = mutable;
                            }
                        }
                        idx++;
                    }
                }
            }

            Log($"SetPlayer: hp={player.Creature?.CurrentHp} gold={player.Gold} relics={player.Relics.Count} deck={player.Deck?.Cards?.Count}");
            return new Dictionary<string, object?>
            {
                ["type"] = "ok",
                ["player"] = PlayerSummary(player),
                // What the relic pickups did, so a caller is never silently
                // handed a loadout weaker than the one it asked for.
                ["pickup_pending"] = pickupPending.Count > 0 ? pickupPending : null,
                ["pickup_skipped"] = pickupSkipped.Count > 0 ? pickupSkipped : null,
                ["pickup_failed"] = pickupFailed.Count > 0 ? pickupFailed : null,
            };
        }
        catch (Exception ex) { return ErrorWithTrace("SetPlayer failed", ex); }
    }

    public Dictionary<string, object?> EnterRoom(string roomType, string? encounter, string? eventId)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            var runState = _runState;
            Log($"EnterRoom: type={roomType} encounter={encounter} event={eventId}");

            AbstractRoom room;
            switch (roomType.ToLowerInvariant())
            {
                case "combat":
                case "monster":
                case "elite":
                {
                    if (string.IsNullOrEmpty(encounter))
                        encounter = "SHRINKER_BEETLE_WEAK"; // default encounter
                    var encModel = ModelDb.GetById<EncounterModel>(new ModelId("ENCOUNTER", encounter));
                    if (encModel == null) return Error($"Unknown encounter: {encounter}");
                    room = new CombatRoom(encModel.ToMutable(), runState);
                    break;
                }
                case "shop":
                    room = new MerchantRoom();
                    break;
                case "rest":
                case "rest_site":
                    room = new RestSiteRoom();
                    break;
                case "event":
                {
                    if (string.IsNullOrEmpty(eventId))
                        return Error("event requires 'event' parameter (e.g. CHANGELING_GROVE)");
                    var evModel = ModelDb.GetById<EventModel>(new ModelId("EVENT", eventId));
                    if (evModel == null) return Error($"Unknown event: {eventId}");
                    room = new EventRoom(evModel);
                    break;
                }
                case "treasure":
                    room = new TreasureRoom(_runState.CurrentActIndex);
                    break;
                default:
                    return Error($"Unknown room type: {roomType}");
            }

            // Same reset select_map_node does: without it the previous fight's
            // unanswered card reward is reported instead of this room, and a fight
            // after a finished one generates no rewards.
            ResetRoomTracking(runState.Players[0]);
            RunManager.Instance.EnterRoom(room).GetAwaiter().GetResult();
            _syncCtx.Pump();
            WaitForActionExecutor();
            return DetectDecisionPoint();
        }
        catch (Exception ex) { return ErrorWithTrace("EnterRoom failed", ex); }
    }

    public Dictionary<string, object?> SetDrawOrder(List<string> cardIds)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            var player = _runState.Players[0];
            var pcs = player.PlayerCombatState;
            if (pcs?.DrawPile == null) return Error("Not in combat");

            var drawList = GetBackingList<CardModel>(pcs.DrawPile, "_cards");
            if (drawList == null) return Error("Cannot access draw pile");

            var newOrder = new List<CardModel>();
            var available = new List<CardModel>(drawList);
            foreach (var cardId in cardIds)
            {
                var match = available.FirstOrDefault(c =>
                    c.Id.Entry.Equals(cardId, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    newOrder.Add(match);
                    available.Remove(match);
                }
            }
            newOrder.AddRange(available);

            drawList.Clear();
            drawList.AddRange(newOrder);

            Log($"SetDrawOrder: {newOrder.Count} cards, top={newOrder.FirstOrDefault()?.Id.Entry}");
            return new Dictionary<string, object?>
            {
                ["type"] = "ok",
                ["draw_pile_count"] = drawList.Count,
                ["top_cards"] = newOrder.Take(5).Select(c => _loc.Card(c.Id.Entry)).ToList(),
            };
        }
        catch (Exception ex) { return ErrorWithTrace("SetDrawOrder failed", ex); }
    }

    // ─── Game actions ───
    public Dictionary<string, object?> LoadSave(string saveJson, string lang = "en")
    {
        try
        {
            _loc.Lang = lang;
            _current = this;
            EnsureModelDbInitialized();

            Log("Loading save file...");

            if (!ValidateSaveSchemaVersion(saveJson, out var schemaError))
                return Error($"Save schema mismatch: {schemaError}");

            var readResult = SaveManager.FromJson<SerializableRun>(saveJson);
            if (!readResult.Success || readResult.SaveData == null)
                return Error($"Failed to parse save file: {readResult.Status} {readResult.ErrorMessage}");

            var save = readResult.SaveData;
            Log($"Save loaded: seed={save.SerializableRng?.Seed}, act={save.CurrentActIndex}, ascension={save.Ascension}");

            _runState = RunState.FromSerializable(save);
            if (_runState == null)
                return Error("Failed to create RunState from save");

            Log($"RunState created, players={_runState.Players?.Count}");

            var netService = new NetSingleplayerGameService();
            RunManager.Instance.SetUpSavedSingleplayer(_runState, save).GetAwaiter().GetResult();
            LocalContext.NetId = netService.NetId;

            // Subscribe once per process: with `reset` reusing the simulator these
            // would otherwise accumulate one handler per run.
            if (!_combatHooksInstalled)
            {
                CombatManager.Instance.TurnStarted += _ => _turnStarted.Set();
                CombatManager.Instance.CombatEnded += _ => _combatEnded.Set();
                _combatHooksInstalled = true;
            }
            // Register once per process. The selector instance is the same for the
            // life of the simulator, and the game rejects a second registration
            // ("A card selector is already active."), which is what blocked reuse.
            if (!_selectorInstalled)
            {
                CardSelectCmd.UseSelector(_cardSelector);
                _selectorInstalled = true;
            }
            LocPatches._bundleSimRef = this;

            var savedRoom = _runState.CurrentRoom;

            // Save visited coords before Launch (EnterAct will clear them)
            var savedVisitedCoords = _runState.VisitedMapCoords?.ToList() ?? new List<MapCoord>();
            var shouldResumeInitialNeow = IsInitialNeowSave(saveJson);
            Log($"Save has {savedVisitedCoords.Count} visited coords");

            RunManager.Instance.Launch();
            Log("Run launched");

            if (savedRoom is MapRoom || savedRoom == null)
            {
                // Preserve Neow for saves created before the first blessing choice.
                // Once the run has visited at least one map node, re-entering Act 1
                // should not send the player back through the Ancient start node.
                if (_runState.CurrentActIndex == 0 && savedVisitedCoords.Count > 0)
                    _runState.ExtraFields.StartedWithNeow = false;
                RunManager.Instance.EnterAct(_runState.CurrentActIndex, doTransition: false).GetAwaiter().GetResult();
                _syncCtx.Pump();
                Log($"Entered Act {_runState.CurrentActIndex}");

                if (shouldResumeInitialNeow && _runState.Map?.StartingMapPoint != null)
                {
                    Log("Restoring initial Neow event");
                    RunManager.Instance.EnterMapCoord(_runState.Map.StartingMapPoint.coord).GetAwaiter().GetResult();
                    _syncCtx.Pump();
                }

                // EnterAct clears visited coords and ActFloor — restore them from save
                if (savedVisitedCoords.Count > 0)
                {
                    if (_runState.VisitedMapCoords == null || _runState.VisitedMapCoords.Count == 0)
                    {
                        foreach (var coord in savedVisitedCoords)
                            _runState.AddVisitedMapCoord(coord);
                    }
                    _runState.ActFloor = savedVisitedCoords.Count;
                    var last = savedVisitedCoords[^1];
                    Log($"Restored map position: floor={_runState.ActFloor}, coord=({last.col},{last.row})");
                }
            }
            else
            {
                Log($"Preserving saved room: {savedRoom.GetType().Name}");
            }

            return DetectDecisionPoint();
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("LoadSave failed", ex);
        }
    }

    /// <summary>
    /// Expected run save <c>schema_version</c> (lazy: first load_save only, so StartRun never fails on reflection).
    /// Order: <c>STS2_SAVE_SCHEMA_VERSION</c> env → reflect sts2.dll → unknown, defer to SaveManager.
    /// </summary>
    private static int? GetExpectedSaveSchemaVersion()
    {
        if (_expectedSaveSchemaVersionReady)
            return _expectedSaveSchemaVersion;
        lock (_expectedSaveSchemaVersionLock)
        {
            if (_expectedSaveSchemaVersionReady)
                return _expectedSaveSchemaVersion;
            _expectedSaveSchemaVersion = ResolveExpectedSaveSchemaVersion();
            _expectedSaveSchemaVersionReady = true;
            return _expectedSaveSchemaVersion;
        }
    }

    private static int? ResolveExpectedSaveSchemaVersion()
    {
        var env = Environment.GetEnvironmentVariable("STS2_SAVE_SCHEMA_VERSION");
        if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env.Trim(), out var envVer))
            return envVer;

        var reflected = TryReflectLatestSaveSchemaVersion();
        if (reflected.HasValue)
            return reflected.Value;

        Console.Error.WriteLine(
            "[Sts2Headless] Could not read save schema from sts2.dll; deferring schema compatibility " +
            "to SaveManager.FromJson. Set STS2_SAVE_SCHEMA_VERSION to enforce a specific version.");
        return null;
    }

    /// <summary>Find static parameterless GetLatestSchemaVersion (or close) on sts2; supports int/uint/long.</summary>
    private static int? TryReflectLatestSaveSchemaVersion()
    {
        var asm = typeof(SerializableRun).Assembly;
        Type[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Cast<Type>().ToArray();
        }

        var candidates = new List<(int score, string typeName, int value)>();
        foreach (var t in types)
        {
            MethodInfo? m;
            try
            {
                foreach (var name in new[] { "GetLatestSchemaVersion", "GetLatestVersion" })
                {
                    m = t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                        null, Type.EmptyTypes, null);
                    if (m == null) continue;
                    var tn = t.FullName ?? "";
                    // Avoid unrelated static GetLatestVersion() elsewhere in the assembly.
                    if (name == "GetLatestVersion" && !tn.Contains("Saves", StringComparison.Ordinal))
                        continue;

                    var conv = TryConvertSchemaNumber(m.Invoke(null, null));
                    if (!conv.HasValue) continue;

                    var score = name == "GetLatestSchemaVersion" ? 100 : 0;
                    if (tn.Contains("Saves", StringComparison.Ordinal)) score += 50;
                    if (tn.Contains("Schema", StringComparison.Ordinal) || tn.Contains("Migration", StringComparison.Ordinal))
                        score += 25;
                    candidates.Add((score, tn, conv.Value));
                }
            }
            catch
            {
                // type may not support full reflection on this runtime
            }
        }

        if (candidates.Count == 0)
            return null;

        var best = candidates.OrderByDescending(c => c.score).ThenBy(c => c.typeName).First();
        return best.value;
    }

    private static int? TryConvertSchemaNumber(object? value) => value switch
    {
        int i => i,
        uint u => u <= int.MaxValue ? (int)u : null,
        long l => l >= int.MinValue && l <= int.MaxValue ? (int)l : null,
        short s => s,
        ushort us => us,
        byte b => b,
        _ => null,
    };

    private static bool ValidateSaveSchemaVersion(string saveJson, out string error)
    {
        error = "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(saveJson);
            var root = doc.RootElement;

            if (!root.TryGetProperty("schema_version", out var versionElem))
            {
                error = "missing schema_version";
                return false;
            }

            if (versionElem.ValueKind != System.Text.Json.JsonValueKind.Number ||
                !versionElem.TryGetInt32(out var schemaVersion))
            {
                error = "schema_version is not a valid integer";
                return false;
            }

            var expected = GetExpectedSaveSchemaVersion();
            if (expected.HasValue && schemaVersion != expected.Value)
            {
                error = $"expected v{expected.Value}, got v{schemaVersion}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"could not inspect save: {ex.Message}";
            return false;
        }
    }

    private static bool TrySetPropertyValue(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(propertyName);
        if (prop?.CanWrite != true)
            return false;
        prop.SetValue(target, value);
        return true;
    }

    private static bool IsInitialNeowSave(string saveJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(saveJson);
            var root = doc.RootElement;

            if (!root.TryGetProperty("current_act_index", out var actIndexElem) || actIndexElem.GetInt32() != 0)
                return false;

            var hasVisitedCoords = root.TryGetProperty("visited_map_coords", out var visitedElem)
                                && visitedElem.ValueKind == System.Text.Json.JsonValueKind.Array
                                && visitedElem.GetArrayLength() > 0;
            if (hasVisitedCoords)
                return false;

            return root.TryGetProperty("extra_fields", out var extraFieldsElem)
                && extraFieldsElem.ValueKind == System.Text.Json.JsonValueKind.Object
                && extraFieldsElem.TryGetProperty("started_with_neow", out var startedElem)
                && startedElem.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryRollbackSerializedSaveToPreRoom(SerializableRun serializableRun, out string error)
    {
        error = "";

        var saveType = serializableRun.GetType();
        var visitedProp = saveType.GetProperty("VisitedMapCoords");
        if (visitedProp == null)
        {
            error = "Save data is missing VisitedMapCoords";
            return false;
        }

        var visitedValue = visitedProp.GetValue(serializableRun);
        var visitedItems = new List<object?>();
        if (visitedValue is System.Collections.IEnumerable visitedEnumerable)
        {
            foreach (var item in visitedEnumerable)
                visitedItems.Add(item);
        }

        if (visitedItems.Count == 0)
        {
            error = "Cannot roll back save before the first room";
            return false;
        }

        visitedItems.RemoveAt(visitedItems.Count - 1);

        var visitedType = visitedProp.PropertyType;
        if (visitedType.IsArray)
        {
            var elementType = visitedType.GetElementType()!;
            var array = Array.CreateInstance(elementType, visitedItems.Count);
            for (int i = 0; i < visitedItems.Count; i++)
                array.SetValue(visitedItems[i], i);
            visitedProp.SetValue(serializableRun, array);
        }
        else if (visitedType.IsGenericType)
        {
            var elementType = visitedType.GetGenericArguments()[0];
            var listType = typeof(List<>).MakeGenericType(elementType);
            var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
            foreach (var item in visitedItems)
                list.Add(item);
            visitedProp.SetValue(serializableRun, list);
        }
        else
        {
            error = $"Unsupported VisitedMapCoords type: {visitedType.Name}";
            return false;
        }

        TrySetPropertyValue(serializableRun, "ActFloor", visitedItems.Count);
        TrySetPropertyValue(serializableRun, "CurrentMapCoord", visitedItems.Count > 0 ? visitedItems[^1] : null);
        TrySetPropertyValue(serializableRun, "PreFinishedRoom", null);
        TrySetPropertyValue(serializableRun, "CurrentRoom", null);
        return true;
    }

    public Dictionary<string, object?> SaveCheckpoint(string? outputPath)
    {
        try
        {
            if (_runState == null)
                return Error("No active run to save");

            if (string.IsNullOrEmpty(outputPath))
                return Error("No output path specified for quit save");

            var currentRoom = _runState.CurrentRoom;
            SerializableRun serializableRun;

            if (currentRoom is MapRoom || currentRoom == null)
            {
                Log($"Saving map checkpoint (room={currentRoom?.GetType().Name ?? "null"}, outputPath={outputPath})...");
                serializableRun = RunManager.Instance.ToSave(currentRoom);
            }
            else
            {
                Log($"Saving pre-room checkpoint from {currentRoom.GetType().Name} (outputPath={outputPath})...");
                serializableRun = RunManager.Instance.ToSave(new MapRoom());
                if (!TryRollbackSerializedSaveToPreRoom(serializableRun, out var rollbackError))
                    return Error($"Cannot save checkpoint: {rollbackError}");
            }

            var saveJson = SaveManager.ToJson(serializableRun);
            Log($"Serialized save: {saveJson.Length} chars");

            var dir = System.IO.Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(outputPath, saveJson);
            Log($"Save written to: {outputPath}");

            return new Dictionary<string, object?>
            {
                ["type"] = "save_result",
                ["success"] = true,
                ["path"] = outputPath,
                ["size"] = saveJson.Length,
                ["room_type"] = currentRoom?.GetType().Name,
            };
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("SaveCheckpoint failed", ex);
        }
    }
    public Dictionary<string, object?> ExecuteAction(string action, Dictionary<string, object?>? args)
    {
        try
        {
            if (_runState == null)
                return Error("No run in progress");

            var player = _runState.Players[0];

            switch (action)
            {
                case "select_map_node":
                    return DoMapSelect(player, args);
                case "play_card":
                    return DoPlayCard(player, args);
                case "end_turn":
                    return DoEndTurn(player);
                case "choose_option":
                    return DoChooseOption(player, args);
                case "select_card_reward":
                    return DoSelectCardReward(player, args);
                case "skip_card_reward":
                    return DoSkipCardReward(player);
                case "card_reward_alternative":
                    return DoCardRewardAlternative(player,
                        args != null && args.TryGetValue("option_id", out var altId) ? altId?.ToString() : null);
                case "reroll_card_reward":
                    if (_cardSelector.HasPendingReward) return DoCardRewardAlternative(player, "REROLL");
                    if (_pendingCardReward == null) return Error("No pending card reward");
                    if (!_pendingCardReward.CanReroll) return Error("This card reward cannot be rerolled");
                    try { _pendingCardReward.Reroll(); _syncCtx.Pump(); }
                    catch (Exception ex) { return Error($"Reroll failed: {ex.Message}"); }
                    return DetectDecisionPoint();
                case "buy_card":
                    return DoBuyCard(player, args);
                case "buy_relic":
                    return DoBuyRelic(player, args);
                case "buy_potion":
                    return DoBuyPotion(player, args);
                case "remove_card":
                    return DoRemoveCard(player);
                case "select_bundle":
                    return DoSelectBundle(player, args);
                case "select_cards":
                    return DoSelectCards(player, args);
                case "skip_select":
                    return DoSkipSelect(player);
                case "use_potion":
                    return DoUsePotion(player, args);
                case "discard_potion":
                    return DoDiscardPotion(player, args);
                case "take_potion_reward":
                    return DoTakePotionReward(player, args);
                case "skip_potion_reward":
                    return DoSkipPotionReward(player);
                case "sphere_click":
                    return DoSphereClick(player, args);
                case "take_relic_reward":
                    return DoRelicReward(player, true);
                case "skip_relic_reward":
                    return DoRelicReward(player, false);
                case "leave_room":
                    return DoLeaveRoom(player);
                case "proceed":
                    return DoProceed(player);
                default:
                    return Error($"Unknown action: {action}");
            }
        }
        catch (Exception ex)
        {
            return ErrorWithTrace($"Action '{action}' failed", ex);
        }
    }

    #region Actions

    /// <summary>
    /// What the state machine does after the queued move, read without rolling
    /// anything: a fixed follow-up is named outright; a random or conditional
    /// branch is reported as its candidate set, because resolving it here would
    /// either consume the monster's RNG or evaluate a condition a turn early.
    /// </summary>
    private static Dictionary<string, object?>? DescribeFollowUp(
        MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState? move)
    {
        if (move == null) return null;
        try
        {
            var next = move.FollowUpState;
            if (next == null) return null;
            if (next is MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState m)
                return new Dictionary<string, object?> { ["kind"] = "move", ["move"] = m.Id };
            if (next is MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.RandomBranchState r)
                return new Dictionary<string, object?>
                {
                    ["kind"] = "random",
                    ["options"] = r.States.Select(w => w.stateId).ToList(),
                };
            if (next is MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.ConditionalBranchState c)
                return new Dictionary<string, object?>
                {
                    ["kind"] = "conditional",
                    // the branch list is private in the game assembly
                    ["options"] = (c.GetType().GetProperty("States",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Public)?.GetValue(c)
                        as System.Collections.IEnumerable)?.Cast<object>()
                        .Select(b => b.GetType().GetField("id")?.GetValue(b) as string)
                        .ToList(),
                };
            return new Dictionary<string, object?> { ["kind"] = "other", ["move"] = next.Id };
        }
        catch { return null; }
    }

    /// <summary>
    /// Forget the previous room's rewards and event progress before entering a new one.
    /// Every way into a room must call this: DetectDecisionPoint reports a pending card
    /// reward ahead of the current room, and DetectPostCombatState skips reward generation
    /// once _rewardsProcessed is set, so a room entered without it either shows the last
    /// fight's card reward over the new fight or gives the new fight no rewards at all.
    /// </summary>
    private void ResetRoomTracking(Player player)
    {
        _rewardsProcessed = false;
        _pendingCardReward = null;
        _pendingSpecialReward = null;
        _pendingRelicRewards.Clear();
        _deferredGold.Clear();
        _treasureRelicPending = false;
        _queuedSpecialRewards.Clear();
        _queuedCardRewards.Clear();
        _pendingPotionRewards.Clear();
        _eventOptionChosen = false;
        _lastEventOptionCount = 0;
        _pendingRewards = null;
        _lastKnownHp = player.Creature?.CurrentHp ?? 0;
    }

    private Dictionary<string, object?> DoMapSelect(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("col") || !args.ContainsKey("row"))
            return Error("select_map_node requires 'col' and 'row'");

        ResetRoomTracking(player);

        var col = Convert.ToInt32(args["col"]);
        var row = Convert.ToInt32(args["row"]);
        var coord = new MapCoord((byte)col, (byte)row);

        Log($"Moving to map coord ({col},{row})");

        // BUG-013: Wait for any pending actions (relic sessions, etc.) to complete before entering new room
        WaitForActionExecutor();
        _syncCtx.Pump();

        // Call EnterMapCoord directly (same as what MoveToMapCoordAction does in TestMode)
        // This avoids the action executor which can swallow errors silently.
        RunManager.Instance.EnterMapCoord(coord).GetAwaiter().GetResult();
        _syncCtx.Pump();
        WaitForActionExecutor();

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoPlayCard(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("card_index"))
            return Error("play_card requires 'card_index'");

        var cardIndex = Convert.ToInt32(args["card_index"]);
        var pcs = player.PlayerCombatState;
        if (pcs == null)
            return Error("Not in combat");

        var hand = pcs.Hand.Cards;
        if (cardIndex < 0 || cardIndex >= hand.Count)
            return Error($"Invalid card index {cardIndex}, hand has {hand.Count} cards");

        var card = hand[cardIndex];

        // Determine target based on card's TargetType first
        // Self/None/All cards: target = null (game handles internally)
        // AnyEnemy cards: use target_index or auto-pick first alive enemy
        Creature? target = null;
        var cardTargetType = card.TargetType;
        if (cardTargetType == TargetType.AnyEnemy)
        {
            // Use caller's target_index if provided
            if (args.TryGetValue("target_index", out var targetObj) && targetObj != null)
            {
                var targetIndex = Convert.ToInt32(targetObj);
                var state = CombatManager.Instance.DebugOnlyGetState();
                if (state != null)
                {
                    var enemies = state.Enemies.Where(e => e != null && e.IsAlive).ToList();
                    if (targetIndex >= 0 && targetIndex < enemies.Count)
                        target = enemies[targetIndex];
                    else
                        // An explicit index the caller got wrong must not fall through to
                        // the single-enemy auto-target below and land on someone else.
                        return Error($"target_index {targetIndex} is out of range: " +
                                     $"{enemies.Count} enemies alive (indices are over alive enemies).");
                }
            }
            // No target_index given: only auto-target when the choice is unambiguous
            // (a single alive enemy). With multiple enemies, picking one is a real game
            // decision — return an error instead of silently targeting enemy 0 (#79).
            if (target == null)
            {
                var state = CombatManager.Instance.DebugOnlyGetState();
                var alive = state?.Enemies?.Where(e => e != null && e.IsAlive).ToList() ?? new();
                if (alive.Count == 1)
                    target = alive[0];
                else if (alive.Count > 1)
                    return Error($"Card {card.Id.Entry} targets a single enemy (AnyEnemy); " +
                                 $"'target_index' is required when multiple enemies are alive ({alive.Count}).");
            }
        }
        // All other target types (None, All, etc.) → leave target as null

        // A pending selection means a game task is parked waiting for an answer,
        // and anything enqueued now sits behind it. If that task never resumes the
        // queue is wedged for the rest of the combat: every later play comes back
        // "still in hand after action" (0 of 100 ever recovered in a soak, even
        // given 300ms of extra pumping). `end_turn` has refused in this situation
        // for a while; `play_card` and `use_potion` did not, so a prompt that
        // appeared a moment after the previous reply was built -- the select_cards
        // race -- turned into a dead combat. Surface the prompt instead.
        if (SelectionPending())
        {
            Log("play_card ignored: a card selection is pending");
            return DetectDecisionPoint();
        }

        // Check if card can be played
        if (!card.CanPlay(out var reason, out var _))
        {
            return Error($"Cannot play card {card.GetType().Name}: {reason}");
        }

        Log($"Playing card {card.GetType().Name} (index {cardIndex}) targeting {(target != null ? target.Monster?.GetType().Name ?? "creature" : "none")}");

        var handCountBefore = hand.Count;

        var playAction = new PlayCardAction(card, target);
        RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(playAction);
        WaitForActionExecutor();

        // Check if card play had no effect (hand unchanged, same card still at same index)
        var handAfter = pcs.Hand.Cards;
        bool Unplayed() =>
            handAfter.Count == handCountBefore
            && cardIndex < handAfter.Count && handAfter[cardIndex] == card;

        // Waiting longer for a queued play was measured and never helps: in a
        // four-minute soak, 0 of 100 dropped cards ever left the hand, even given
        // 300ms of extra pumping. The queue is wedged, not slow, so report it
        // immediately rather than paying the latency on every later card.
        if (Unplayed())
        {
            Log($"Card {card.GetType().Name} never left hand: queue wedged "
                + $"(executor running={RunManager.Instance.ActionExecutor.IsRunning})");
            return Error($"Card could not be played (still in hand after action): {card.GetType().Name} [{card.Id}]");
        }

        return DetectDecisionPoint();
    }

    // A card selection can be raised *during* the enemy turn: Knowledge Demon opens
    // its fight with one. That is an unresolved prompt, not a deadlock, and the
    // end-turn escalation ladder must not treat it as one -- cancelling destroys the
    // action that raised the prompt, and the ladder then fabricates a game_over, so
    // the fight was unwinnable at any HP behind any amount of block.
    private bool SelectionPending() =>
        _cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward || _pendingBundles != null;

    // Finish an enemy turn that was interrupted by a prompt, once that prompt has been
    // answered. Bounded, and a no-op when the play phase is already back.
    private void PumpUntilPlayPhase(int iterations = 100, int sleepMs = 10)
    {
        if (CombatManager.Instance == null || !CombatManager.Instance.IsInProgress) return;
        var player = (_runState != null && _runState.Players.Count > 0) ? _runState.Players[0] : null;
        YieldPatches.SuppressYield = true;
        try
        {
            for (int i = 0; i < iterations; i++)
            {
                _syncCtx.Pump();
                if (IsPlayPhase() || _combatEnded.IsSet || SelectionPending()) break;
                if (!CombatManager.Instance.IsInProgress) break;
                if (player?.Creature?.IsDead == true) break;
                Thread.Sleep(sleepMs);
            }
        }
        finally { YieldPatches.SuppressYield = false; }
    }

    // STS2 build 23372702 removed CombatManager.IsPlayPhase (global) in favor of a
    // per-player PlayerCombatState.Phase. Headless is single-player, so the local
    // player (Players[0]) being in the Play phase is the equivalent signal.
    /// <summary>
    /// Is anything alive to be hit? A play phase with nothing alive is the gap
    /// in a multi-phase boss fight (the act 3 Test Subject dies and comes back)
    /// or the tail of a finished fight -- in both cases every targeted play is
    /// refused with "still in hand after action".
    /// </summary>
    private bool HasLiveEnemies()
    {
        try
        {
            var enemies = CombatManager.Instance?.DebugOnlyGetState()?.Enemies;
            return enemies != null && enemies.Any(e => e != null && e.IsAlive);
        }
        catch { return true; }   // unknown: behave as before rather than skip a turn
    }

    private bool IsPlayPhase()
    {
        var p = (_runState != null && _runState.Players.Count > 0) ? _runState.Players[0] : null;
        return p?.PlayerCombatState?.Phase == MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play;
    }

    private Dictionary<string, object?> DoEndTurn(Player player)
    {
        // A pending card / card-reward / bundle selection is an unresolved prompt; ending
        // the turn here would silently mutate combat instead. Surface the prompt unchanged
        // and let the caller resolve it first (#61).
        if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward || _pendingBundles != null)
        {
            Log("end_turn ignored: a card selection is pending");
            return DetectDecisionPoint();
        }

        if (!IsPlayPhase())
        {
            // Might be between phases — pump and check
            _syncCtx.Pump();
            if (!IsPlayPhase())
            {
                if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead)
                    return DetectDecisionPoint();
                // Brief wait for ThreadPool if sync context didn't catch it
                Thread.Sleep(100);
                _syncCtx.Pump();
                if (!IsPlayPhase())
                    return DetectDecisionPoint();
            }
        }

        // Ensure no actions are still running before ending turn
        WaitForActionExecutor();

        Log($"Ending turn (round={CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0})");
        _turnStarted.Reset();
        _combatEnded.Reset();

        // Enable SuppressYield so Task.Yield() runs inline during enemy turn processing.
        // This prevents deadlocks during boss fights (e.g., Vantom) where continuations
        // would otherwise be posted to ThreadPool and never complete.
        // Keep SuppressYield=true through the initial fallback wait loop — multi-hit
        // attacks (e.g., 10x2) have continuations between hits that also need suppression.
        // PlayerCmd.EndTurn is a no-op when the player is already flagged ready:
        //     if (!IsPlayerReadyToEndTurn(player)) { ... SetReadyToEndTurn(...) }
        // So a request arriving while the previous one is still being processed
        // changes nothing, returns the identical state, and cannot be rescued by
        // the escalation ladder below -- that only runs once the play phase has
        // gone. A client that keeps asking gets the same answer forever: one
        // 15-minute training run logged 104,165 end_turns of which 18,367
        // changed nothing observable. Wait for the turn to turn over instead.
        bool alreadyReady = false;
        try { alreadyReady = CombatManager.Instance.IsPlayerReadyToEndTurn(player); }
        catch { }
        int roundBefore = CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0;
        if (alreadyReady)
            Log("end_turn: player was already ready; waiting for the turn to turn over");

        YieldPatches.SuppressYield = true;
        try
        {
            if (!alreadyReady)
                PlayerCmd.EndTurn(player, canBackOut: false);
            _syncCtx.Pump();

            // Give the turnover a short chance while we are still in the play
            // phase. Short on purpose: measured over 1.29M end_turns, the
            // already-ready state resolves on its own in under 3% of cases, and
            // an undo-and-retry escalation fixed only 798 of 27,410 attempts
            // while costing ~1.05s each. So detect it, spend a few milliseconds,
            // and hand the state back -- the client retires the dead action and
            // moves on, which is 50x cheaper than hoping.
            for (int i = 0; i < 10; i++)
            {
                if (_turnStarted.IsSet || _combatEnded.IsSet) break;
                if (SelectionPending()) break;
                if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead) break;
                if ((CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0)
                        != roundBefore) break;
                if (!IsPlayPhase()) break;     // the ladder below owns that case
                _syncCtx.Pump();
                Thread.Sleep(2);
            }

        }
        finally
        {
            YieldPatches.SuppressYield = false;
        }

        // The enemy turn raised a prompt (Knowledge Demon's opening debuff). Hand it to
        // the caller; select_cards / skip_select resumes the turn from there.
        if (SelectionPending())
        {
            Log("end_turn yielded: card selection raised during the enemy turn");
            return DetectDecisionPoint();
        }

        // Second fallback: if still stuck after SuppressYield window, cancel and retry.
        // The WaitUntilQueue TCS is likely deadlocked.
        if (CombatManager.Instance.IsInProgress && !IsPlayPhase() && !player.Creature.IsDead
                && !_combatEnded.IsSet    // combat is over: there is no play phase to wait for
                && !SelectionPending())   // a prompt is waiting on us, not the other way round
        {
            Log("EndTurn stuck, cancelling and retrying with SuppressYield...");
            try
            {
                RunManager.Instance.ActionExecutor.Cancel();
                _syncCtx.Pump();
                Thread.Sleep(50);
                _syncCtx.Pump();

                // Reset the player ready state and try again with SuppressYield
                CombatManager.Instance.UndoReadyToEndTurn(player);
                _syncCtx.Pump();

                YieldPatches.SuppressYield = true;
                try
                {
                    PlayerCmd.EndTurn(player, canBackOut: false);
                    _syncCtx.Pump();
                }
                finally
                {
                    YieldPatches.SuppressYield = false;
                }

                for (int i = 0; i < 100; i++)
                {
                    _syncCtx.Pump();
                    if (_turnStarted.IsSet || _combatEnded.IsSet) break;
                    if (SelectionPending()) break;   // surface the prompt, do not escalate
                    if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead) break;
                    if (IsPlayPhase()) break;
                    Thread.Sleep(10);
                }
            }
            catch (Exception ex) { Log($"Cancel retry: {ex.Message}"); }

            // NUCLEAR OPTION: If STILL stuck after 2 attempts, use ThreadPool to force
            // the enemy turn processing to complete with SuppressYield permanently on.
            if (CombatManager.Instance.IsInProgress && !IsPlayPhase() && !player.Creature.IsDead
                && !_combatEnded.IsSet    // combat is over: there is no play phase to wait for
                && !SelectionPending())   // a prompt is waiting on us, not the other way round
            {
                var stuckState = CombatManager.Instance.DebugOnlyGetState();
                var stuckEnemies = stuckState?.Enemies?.Where(e => e != null && e.IsAlive)
                    .Select(e => $"{e.Monster?.GetType().Name}(hp={e.CurrentHp})").ToList();
                Log($"EndTurn STILL stuck after retry — nuclear fallback. Round={stuckState?.RoundNumber}, " +
                    $"Enemies=[{string.Join(",", stuckEnemies ?? new())}], " +
                    $"IsPlayPhase={IsPlayPhase()}, " +
                    $"IsInProgress={CombatManager.Instance.IsInProgress}, " +
                    $"ActionExecutor.IsRunning={RunManager.Instance.ActionExecutor.IsRunning}");
                try
                {
                    // Cancel again and undo
                    RunManager.Instance.ActionExecutor.Cancel();
                    _syncCtx.Pump();
                    CombatManager.Instance.UndoReadyToEndTurn(player);
                    _syncCtx.Pump();
                    Thread.Sleep(50);

                    // Run EndTurn on ThreadPool with SuppressYield permanently on
                    YieldPatches.SuppressYield = true;
                    var endTurnTask = Task.Run(() =>
                    {
                        PlayerCmd.EndTurn(player, canBackOut: false);
                    });

                    // Aggressively pump sync context while waiting (up to 5 seconds)
                    for (int i = 0; i < 500; i++)
                    {
                        _syncCtx.Pump();
                        if (endTurnTask.IsCompleted) break;
                        if (_turnStarted.IsSet || _combatEnded.IsSet) break;
                        if (SelectionPending()) break;
                        if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead) break;
                        if (IsPlayPhase()) break;
                        Thread.Sleep(10);
                    }
                    YieldPatches.SuppressYield = false;

                    // If still not play phase, try just waiting a bit more
                    if (CombatManager.Instance.IsInProgress && !IsPlayPhase() && !player.Creature.IsDead
                && !_combatEnded.IsSet    // combat is over: there is no play phase to wait for
                && !SelectionPending())   // a prompt is waiting on us, not the other way round
                    {
                        for (int i = 0; i < 200; i++)
                        {
                            _syncCtx.Pump();
                            Thread.Sleep(10);
                            if (SelectionPending()) break;
                            if (IsPlayPhase() || !CombatManager.Instance.IsInProgress || player.Creature.IsDead)
                                break;
                        }
                    }

                    if (IsPlayPhase())
                        Log("Nuclear fallback SUCCEEDED — play phase resumed");
                    else
                    {
                        Log("Nuclear fallback FAILED — forcing game_over to escape deadlock");
                        return GameOverState(false);
                    }
                }
                catch (Exception ex)
                {
                    Log($"Nuclear fallback error: {ex.Message}");
                    YieldPatches.SuppressYield = false;
                }
            }
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectCardReward(Player player, Dictionary<string, object?>? args)
    {
        // Handle event-triggered card reward (blocking GetSelectedCardReward)
        if (_cardSelector.HasPendingReward)
        {
            if (args == null || !args.ContainsKey("card_index"))
                return Error("select_card_reward requires 'card_index'");
            var idx = Convert.ToInt32(args["card_index"]);
            Log($"Resolving event card reward: index {idx}");
            _cardSelector.ResolveReward(idx);
            Thread.Sleep(50);
            _syncCtx.Pump();
            WaitForActionExecutor();
            JoinParkedTask();
            return DetectDecisionPoint();
        }

        if (_pendingSpecialReward != null)
        {
            var special = _pendingSpecialReward;
            _pendingSpecialReward = _queuedSpecialRewards.Count > 0 ? _queuedSpecialRewards.Dequeue() : null;
            try { special.SelectUnsynchronized().GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch (Exception ex) { Log($"Take special card reward: {ex.Message}"); }
            return DetectDecisionPoint();
        }
        if (_pendingCardReward == null)
            return Error("No pending card reward");
        if (args == null || !args.ContainsKey("card_index"))
            return Error("select_card_reward requires 'card_index'");

        var cardIndex = Convert.ToInt32(args["card_index"]);
        var cards = _pendingCardReward.Cards.ToList();
        if (cardIndex < 0 || cardIndex >= cards.Count)
            return Error($"Invalid card index {cardIndex}, {cards.Count} cards available");

        var card = cards[cardIndex];
        Log($"Selected card reward: {card.GetType().Name}");

        // Add card to deck
        try
        {
            MegaCrit.Sts2.Core.Commands.CardPileCmd
                .Add(card, MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck)
                .GetAwaiter().GetResult();
            _syncCtx.Pump();
            RunManager.Instance.RewardSynchronizer.SyncLocalObtainedCard(card);
        }
        catch (Exception ex) { Log($"Add card to deck: {ex.Message}"); }

        _pendingCardReward = _queuedCardRewards.Count > 0 ? _queuedCardRewards.Dequeue() : null;
        // Check if more rewards pending
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSkipCardReward(Player player)
    {
        if (_cardSelector.HasPendingReward && HasSacrifice(_cardSelector.PendingRewardAlternatives))
            return DoCardRewardAlternative(player, "SACRIFICE");
        if (!_cardSelector.HasPendingReward && _pendingSpecialReward == null
            && HasSacrifice(RewardAlternatives(_pendingCardReward)))
            return DoCardRewardAlternative(player, "SACRIFICE");
        if (_cardSelector.HasPendingReward)
        {
            Log("Skipping event card reward");
            _cardSelector.SkipReward();
            Thread.Sleep(50);
            _syncCtx.Pump();
            WaitForActionExecutor();
            JoinParkedTask();
            return DetectDecisionPoint();
        }
        if (_pendingSpecialReward != null)
        {
            var special = _pendingSpecialReward;
            _pendingSpecialReward = _queuedSpecialRewards.Count > 0 ? _queuedSpecialRewards.Dequeue() : null;
            try { special.OnSkipped(); } catch (Exception ex) { Log($"Skip special card reward: {ex.Message}"); }
            return DetectDecisionPoint();
        }
        if (_pendingCardReward != null)
        {
            Log("Skipping card reward");
            _pendingCardReward.OnSkipped();
            _pendingCardReward = _queuedCardRewards.Count > 0 ? _queuedCardRewards.Dequeue() : null;
        }
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoBuyCard(Player player, Dictionary<string, object?>? args)
    {
        var shopInv = ActiveInventory();
        if (shopInv == null) return Error("Not in a shop");
        if (args == null || !args.ContainsKey("card_index"))
            return Error("buy_card requires 'card_index'");

        var idx = Convert.ToInt32(args["card_index"]);
        var allEntries = shopInv.CharacterCardEntries
            .Concat(shopInv.ColorlessCardEntries).ToList();
        if (idx < 0 || idx >= allEntries.Count)
            return Error($"Invalid card index {idx}");

        var entry = allEntries[idx];
        if (!entry.IsStocked) return Error("Card already purchased");
        if (player.Gold < entry.Cost) return Error("Not enough gold");

        try
        {
            entry.OnTryPurchaseWrapper(shopInv).GetAwaiter().GetResult();
            _syncCtx.Pump();
            Log($"Bought card: {entry.CreationResult?.Card?.GetType().Name ?? "?"} for {entry.Cost}g");
        }
        catch (Exception ex) { return Error($"Buy card failed: {ex.Message}"); }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoBuyRelic(Player player, Dictionary<string, object?>? args)
    {
        var shopInv = ActiveInventory();
        if (shopInv == null) return Error("Not in a shop");
        if (args == null || !args.ContainsKey("relic_index"))
            return Error("buy_relic requires 'relic_index'");

        var idx = Convert.ToInt32(args["relic_index"]);
        var entries = shopInv.RelicEntries;
        if (idx < 0 || idx >= entries.Count) return Error($"Invalid relic index {idx}");

        var entry = entries[idx];
        if (!entry.IsStocked) return Error("Relic already purchased");
        if (player.Gold < entry.Cost) return Error("Not enough gold");

        try
        {
            // The pickup effect can open a card_select (e.g. KIFUDA → enchant up to 3 with
            // Adroit, #80). Run the purchase on a background task and yield as soon as a
            // pending selection appears so the caller can resolve it; the background task
            // continues once the selector's TCS is fed by select_cards.
            var inv = shopInv;
            var task = Task.Run(() => entry.OnTryPurchaseWrapper(inv));
            _parkedTask = task;
            for (int i = 0; i < PollIters; i++)
            {
                _syncCtx.Pump();
                if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward) break;
                if (_pendingBundles != null) break;
                if (task.IsCompleted) break;
                Thread.Sleep(PollMs);
            }
            if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward || _pendingBundles != null)
            {
                Log($"Buy relic {entry.Model?.GetType().Name ?? "relic"}: yielded for pending selection");
                return DetectDecisionPoint();
            }
            if (!task.IsCompleted) task.Wait(2000);
            _syncCtx.Pump();
            // entry.Model is null once the entry has been consumed, and dereferencing
            // it here threw *after* the purchase had completed -- the catch below then
            // reported a failure for a relic the player had already been given and paid
            // for, leaving the client with a stale gold balance.
            Log($"Bought relic: {entry.Model?.GetType().Name ?? "relic"} for {entry.Cost}g");
        }
        catch (Exception ex) { return Error($"Buy relic failed: {ex.Message}"); }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoBuyPotion(Player player, Dictionary<string, object?>? args)
    {
        var shopInv = ActiveInventory();
        if (shopInv == null) return Error("Not in a shop");
        if (args == null || !args.ContainsKey("potion_index"))
            return Error("buy_potion requires 'potion_index'");

        var idx = Convert.ToInt32(args["potion_index"]);
        var entries = shopInv.PotionEntries;
        if (idx < 0 || idx >= entries.Count) return Error($"Invalid potion index {idx}");

        var entry = entries[idx];
        if (!entry.IsStocked) return Error("Potion already purchased");
        if (player.Gold < entry.Cost) return Error("Not enough gold");
        // With every slot full the purchase silently does nothing: no gold spent,
        // the entry stays stocked, and the command still reports success. A client
        // that picks actions from the exported state then has a legal no-op it can
        // repeat forever (an RL agent of mine burned 1,817 of them in one run).
        var slots = PotionSlots(player);
        if (slots != null && slots.Count > 0)
        {
            bool free = false;
            for (int i = 0; i < slots.Count; i++) if (slots[i] == null) { free = true; break; }
            if (!free) return Error("No empty potion slot");
        }

        try
        {
            entry.OnTryPurchaseWrapper(shopInv).GetAwaiter().GetResult();
            _syncCtx.Pump();
            Log($"Bought potion: {entry.Model.GetType().Name} for {entry.Cost}g");
        }
        catch (Exception ex)
        {
            // Potion purchase sometimes NullRefs in headless (missing potion slot UI)
            Log($"Buy potion failed: {ex.Message}");
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoRemoveCard(Player player)
    {
        var shopInv = ActiveInventory();
        if (shopInv == null) return Error("Not in a shop");

        var removal = shopInv.CardRemovalEntry;
        if (removal == null) return Error("No card removal available");
        // One removal per shop visit. OnTryPurchase does not refuse a used entry by
        // itself (the game's merchant UI greys the button out), so without this a
        // caller could buy it again and again: one seed removed 9 cards in one shop.
        if (removal.Used || !removal.IsStocked)
            return Error("Card removal already used at this shop");
        if (player.Gold < removal.Cost) return Error("Not enough gold");

        try
        {
            // Run on background thread so card selection can pause (same pattern as event options).
            // Mark the entry used once the purchase actually completes (a card was chosen and
            // paid for), unless the game already did; a cancelled selection leaves it stocked.
            var task = Task.Run(async () =>
            {
                var bought = await removal.OnTryPurchaseWrapper(shopInv);
                if (bought && !removal.Used) removal.SetUsed();
                Log($"Card removal purchase: bought={bought} used={removal.Used} next cost={removal.Cost}");
                return bought;
            });
            _parkedTask = task;
            for (int i = 0; i < PollIters; i++)
            {
                _syncCtx.Pump();
                if (_cardSelector.HasPending) break;
                if (task.IsCompleted) break;
                Thread.Sleep(PollMs);
            }
            if (_cardSelector.HasPending)
            {
                WaitForActionExecutor();
                return DetectDecisionPoint();
            }
            if (!task.IsCompleted) task.Wait(2000);
            _syncCtx.Pump();
            Log($"Removed card for {removal.Cost}g");
        }
        catch (Exception ex) { return Error($"Remove card failed: {ex.Message}"); }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectBundle(Player player, Dictionary<string, object?>? args)
    {
        if (_pendingBundleTcs == null || _pendingBundles == null)
            return Error("No pending bundle selection");
        if (args == null || !args.ContainsKey("bundle_index"))
            return Error("select_bundle requires 'bundle_index'");

        var idx = Convert.ToInt32(args["bundle_index"]);
        Log($"Bundle selection: pack {idx}");
        var bundles = _pendingBundles;
        var tcs = _pendingBundleTcs;
        _pendingBundles = null;
        _pendingBundleTcs = null;

        // Set result directly (no ContinueWith/ThreadPool)
        var selected = (idx >= 0 && idx < bundles.Count) ? bundles[idx] : bundles[0];
        tcs.TrySetResult(selected);

        _syncCtx.Pump();
        WaitForActionExecutor();
        JoinParkedTask();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectCards(Player player, Dictionary<string, object?>? args)
    {
        if (!_cardSelector.HasPending)
            return Error("No pending card selection");
        if (args == null || !args.ContainsKey("indices"))
            return Error("select_cards requires 'indices' (comma-separated card indices)");

        var indicesStr = args["indices"]?.ToString() ?? "";
        var indices = indicesStr.Split(',')
            .Select(s => int.TryParse(s.Trim(), out var v) ? v : -1)
            .Where(i => i >= 0)
            .ToArray();

        Log($"Card selection: indices [{string.Join(",", indices)}]");
        _cardSelector.ResolvePendingByIndices(indices);
        _syncCtx.Pump();
        WaitForActionExecutor();
        JoinParkedTask();
        // The prompt may have interrupted an enemy turn; carry it through to the next
        // play phase so the caller gets a playable state rather than a frozen one.
        PumpUntilPlayPhase();

        // Extra wait for rest-site SMITH: the background ChooseLocalOption task
        // needs time to complete the upgrade after card selection resolves.
        if (_runState?.CurrentRoom is RestSiteRoom)
        {
            Settle(200);
            _syncCtx.Pump();
            WaitForActionExecutor();
            // Force to map after SMITH completes (same pattern as HEAL)
            Log("Card selection in rest site (SMITH), forcing to map");
            ForceToMap();
            return MapSelectState();
        }

        // Extra wait for shop card removal: the purchase task needs to finish
        if (_runState?.CurrentRoom is MerchantRoom)
        {
            Settle(200);
            _syncCtx.Pump();
            WaitForActionExecutor();
            Log("Card selection in shop (card removal), refreshing shop state");
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSkipSelect(Player player)
    {
        if (_cardSelector.HasPending)
        {
            Log("Skipping card selection");
            _cardSelector.CancelPending();
            _syncCtx.Pump();
            WaitForActionExecutor();
            JoinParkedTask();
            PumpUntilPlayPhase();
        }
        return DetectDecisionPoint();
    }

    /// <summary>
    /// Can this potion be used in the current room, per the game's own rules?
    /// `use_potion` used to enqueue the action regardless, see the potion still
    /// sitting in the belt, and then discard it by hand -- so using a potion
    /// outside its allowed context destroyed it and did nothing at all.
    /// </summary>
    private static bool CanUsePotion(MegaCrit.Sts2.Core.Models.PotionModel potion)
    {
        try
        {
            if (potion.Usage == MegaCrit.Sts2.Core.Entities.Potions.PotionUsage.CombatOnly
                && !(CombatManager.Instance?.IsInProgress ?? false))
                return false;
            return potion.PassesCustomUsabilityCheck;
        }
        catch { return true; }   // unknown: let the engine decide rather than mask it out
    }

    /// <summary>
    /// The Fake Merchant's reaction to a thrown Foul Potion lives entirely behind
    /// the view node: `FoulPotion.OnUse` only reaches it when
    /// `EventRoom.LocalMutableEvent.Node is NFakeMerchant`, which headless never
    /// has, so the potion was consumed and nothing happened. This calls the same
    /// public model method the view would (`FakeMerchant.FoulPotionThrown`), which
    /// sets StartedFight and enters FakeMerchantEventEncounter.
    /// </summary>
    private void ThrowFoulPotionAtFakeMerchant(MegaCrit.Sts2.Core.Models.PotionModel potion)
    {
        if (_runState?.CurrentRoom is not EventRoom eventRoom) return;
        if (eventRoom.CanonicalEvent is not MegaCrit.Sts2.Core.Models.Events.FakeMerchant) return;
        if (potion is not MegaCrit.Sts2.Core.Models.Potions.FoulPotion foul) return;
        if (RunManager.Instance.EventSynchronizer?.GetLocalEvent()
                is not MegaCrit.Sts2.Core.Models.Events.FakeMerchant local) return;
        try
        {
            Log("Foul Potion thrown at the Fake Merchant: entering the fight");
            var task = Task.Run(() => local.FoulPotionThrown(foul));
            _parkedTask = task;
            for (int i = 0; i < 200; i++)
            {
                _syncCtx.Pump();
                if (task.IsCompleted) break;
                if (CombatManager.Instance.IsInProgress && IsPlayPhase()) break;
                Thread.Sleep(5);
            }
            _syncCtx.Pump();
            WaitForActionExecutor();
        }
        catch (Exception ex) { Log($"Foul Potion at Fake Merchant failed: {ex.Message}"); }
    }

    private Dictionary<string, object?> DoUsePotion(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("potion_index"))
            return Error("use_potion requires 'potion_index'");

        var idx = Convert.ToInt32(args["potion_index"]);
        var potionsList = player.Potions?.ToList() ?? new();
        if (idx < 0 || idx >= potionsList.Count) return Error($"Invalid potion index {idx}");
        var potion = potionsList[idx];
        if (potion == null) return Error($"No potion at index {idx}");

        // Determine target based on potion's TargetType first, then fall back to target_index
        Creature? target = null;
        var potionTargetType = potion.TargetType;

        // Self-targeting potions (Flex, Fortifier, etc.) ALWAYS target the player
        // regardless of any target_index the caller provides
        if (potionTargetType == TargetType.Self)
        {
            target = player.Creature;
        }
        // TargetedNoCreature means exactly that: the thing being targeted is not a
        // creature (the Foul Potion is thrown at a merchant). Handing the player's
        // own creature over sets UsePotionAction.TargetPlayerId, which routes
        // ExecuteAction down a branch where the resolved creature then fails
        // IsValidTarget -- so OnUse never ran, the effect was lost, and the potion
        // was discarded anyway. Leave the target null and let the potion decide.
        else if (potionTargetType == TargetType.TargetedNoCreature)
        {
            target = null;
        }
        else if (potionTargetType == TargetType.AnyEnemy)
        {
            // Use caller's target_index if provided, otherwise pick first alive enemy
            if (args.TryGetValue("target_index", out var tObj) && tObj != null)
            {
                var targetIdx = Convert.ToInt32(tObj);
                var combatState = CombatManager.Instance.DebugOnlyGetState();
                if (combatState != null)
                {
                    var enemies = combatState.Enemies.Where(e => e != null && e.IsAlive).ToList();
                    if (targetIdx >= 0 && targetIdx < enemies.Count)
                        target = enemies[targetIdx];
                    else
                        // Same rule as play_card: a bad explicit index is an error, not a retarget.
                        return Error($"target_index {targetIdx} is out of range: " +
                                     $"{enemies.Count} enemies alive (indices are over alive enemies).");
                }
            }
            // Same single-enemy rule as play_card: only auto-target when unambiguous (#79).
            if (target == null && CombatManager.Instance.IsInProgress)
            {
                var combatState = CombatManager.Instance.DebugOnlyGetState();
                var alive = combatState?.Enemies?.Where(e => e != null && e.IsAlive).ToList() ?? new();
                if (alive.Count == 1)
                    target = alive[0];
                else if (alive.Count > 1)
                    return Error($"Potion {potion.Id.Entry} targets a single enemy (AnyEnemy); " +
                                 $"'target_index' is required when multiple enemies are alive ({alive.Count}).");
            }
        }
        // All other target types (None, All, etc.) → leave target as null

        if (SelectionPending())
        {
            Log("use_potion ignored: a card selection is pending");
            return DetectDecisionPoint();
        }

        if (!CanUsePotion(potion))
            return Error($"Potion {potion.Id.Entry} cannot be used here "
                         + $"(usage {potion.Usage})");

        Log($"Using potion: {potion.GetType().Name} at slot {idx} target={target?.GetType().Name ?? "none"}");
        try
        {
            var action = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(potion, target, CombatManager.Instance.IsInProgress);
            RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(action);
            WaitForActionExecutor();
            _syncCtx.Pump();

            // Effect may require card_select before the potion slot clears — do not discard as "stuck".
            if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward)
                return DetectDecisionPoint();

            ThrowFoulPotionAtFakeMerchant(potion);

            // Verify potion was consumed
            var afterPotions = player.Potions?.ToList() ?? new();
            if (afterPotions.Contains(potion))
            {
                // Potion wasn't consumed — manually discard it
                Log("Potion not consumed by action, manually discarding");
                MegaCrit.Sts2.Core.Commands.PotionCmd.Discard(potion).GetAwaiter().GetResult();
                _syncCtx.Pump();
            }
        }
        catch (Exception ex)
        {
            Log($"Use potion failed: {ex.Message}");
            // Try manual discard as fallback
            try { MegaCrit.Sts2.Core.Commands.PotionCmd.Discard(potion).GetAwaiter().GetResult(); } catch { }
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoDiscardPotion(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("potion_index"))
            return Error("discard_potion requires 'potion_index'");

        var idx = Convert.ToInt32(args["potion_index"]);
        var potionsList = player.Potions?.ToList() ?? new();
        if (idx < 0 || idx >= potionsList.Count) return Error($"Invalid potion index {idx}");
        var potion = potionsList[idx];
        if (potion == null) return Error($"No potion at index {idx}");

        MegaCrit.Sts2.Core.Commands.PotionCmd.Discard(potion).GetAwaiter().GetResult();
        _syncCtx.Pump();
        return DetectDecisionPoint();
    }

    /// <summary>
    /// Claim the potion reward that is waiting. With `discard_index` the held
    /// potion at that index is thrown away first, which is the swap the game's
    /// reward screen offers when the belt is full.
    /// </summary>
    private Dictionary<string, object?> DoTakePotionReward(Player player, Dictionary<string, object?>? args)
    {
        if (_potionWait == null && _pendingPotionRewards.Count == 0)
            return Error("No pending potion reward");
        if (args != null && args.ContainsKey("discard_index"))
        {
            var idx = Convert.ToInt32(args["discard_index"]);
            var held = player.Potions?.ToList() ?? new();
            if (idx < 0 || idx >= held.Count || held[idx] == null)
                return Error($"Invalid potion index {idx}");
            MegaCrit.Sts2.Core.Commands.PotionCmd.Discard(held[idx]).GetAwaiter().GetResult();
            _syncCtx.Pump();
        }
        if (!player.HasOpenPotionSlots) return Error("No empty potion slot");
        if (_potionWait != null) return AnswerPotionWait(true);
        var reward = _pendingPotionRewards[0];
        _pendingPotionRewards.RemoveAt(0);
        try { reward.SelectUnsynchronized().GetAwaiter().GetResult(); _syncCtx.Pump(); }
        catch (Exception ex) { Log($"Take potion reward: {ex.Message}"); }
        return DetectDecisionPoint();
    }

    /// <summary>
    /// Called on the task that is offering a potion reward. Blocks until the
    /// client answers when the belt is full; returns true to leave the potion.
    /// </summary>
    private bool AskAboutPotion(MegaCrit.Sts2.Core.Rewards.PotionReward reward)
    {
        var player = _runState?.Players[0];
        if (_rewardWaitsAbandoned) return true;
        if (!PotionRewardDecisions || player == null || player.HasOpenPotionSlots) return false;
        // Nothing can answer if this is the thread that reads commands.
        if (Environment.CurrentManagedThreadId == _mainThreadId) return false;
        var wait = new ManualResetEventSlim(false);
        _potionTake = false;
        _offeredPotion = reward;
        _potionWait = wait;
        wait.Wait(TimeSpan.FromMinutes(10));
        _potionWait = null;
        _offeredPotion = null;
        return !_potionTake;
    }

    /// <summary>Same as AskAboutPotion, for a relic: always asked when the switch is on.</summary>
    private bool AskAboutRelic(MegaCrit.Sts2.Core.Rewards.RelicReward reward)
    {
        if (_rewardWaitsAbandoned) return true;
        if (!PotionRewardDecisions || _runState == null || reward.Relic == null) return false;
        if (Environment.CurrentManagedThreadId == _mainThreadId) return false;
        var wait = new ManualResetEventSlim(false);
        _potionTake = false;
        _offeredRelic = reward;
        _potionWait = wait;
        wait.Wait(TimeSpan.FromMinutes(10));
        _potionWait = null;
        _offeredRelic = null;
        return !_potionTake;
    }

    private static MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereCell[,]? SphereCells(
        MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame game) =>
        game.GetType().GetField("cells", NonPublic | System.Reflection.BindingFlags.Public)
            ?.GetValue(game) as MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereCell[,];

    /// <summary>
    /// The sphere as the player sees it: which tiles are still covered, and for
    /// each uncovered tile what it shows. An item is described (kind, where it
    /// lies, how big it is) once any tile of it is uncovered -- the screen draws
    /// that part of its picture -- and nothing is said about items still fully
    /// covered.
    /// </summary>
    private Dictionary<string, object?> CrystalSphereState(Player player)
    {
        var game = _sphere!;
        var cells = SphereCells(game);
        var items = game.Items.ToList();
        static string Kind(object item) => item.GetType().Name.Replace("CrystalSphere", "");
        var grid = new List<Dictionary<string, object?>>();
        var seen = new HashSet<int>();
        if (cells != null)
        {
            for (int x = 0; x < cells.GetLength(0); x++)
                for (int y = 0; y < cells.GetLength(1); y++)
                {
                    var cell = cells[x, y];
                    var entry = new Dictionary<string, object?>
                    {
                        ["x"] = x, ["y"] = y, ["hidden"] = cell.IsHidden,
                    };
                    if (!cell.IsHidden && cell.Item != null)
                    {
                        var index = items.IndexOf(cell.Item);
                        entry["item"] = Kind(cell.Item);
                        entry["item_index"] = index;
                        seen.Add(index);
                    }
                    grid.Add(entry);
                }
        }
        var shown = seen.OrderBy(i => i).Where(i => i >= 0).Select(i => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["kind"] = Kind(items[i]),
            ["x"] = items[i].Position.X, ["y"] = items[i].Position.Y,
            ["w"] = items[i].Size.X, ["h"] = items[i].Size.Y,
            ["good"] = items[i].IsGood,
            // every tile of it uncovered: it will be handed over at the end
            ["revealed"] = cells != null && Enumerable.Range(0, cells.GetLength(0)).All(cx =>
                Enumerable.Range(0, cells.GetLength(1)).All(cy =>
                    cells[cx, cy].Item != items[i] || !cells[cx, cy].IsHidden)),
        }).ToList();
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "crystal_sphere",
            ["context"] = RunContext(),
            ["divinations"] = game.DivinationCount,
            ["width"] = game.GridSize.X,
            ["height"] = game.GridSize.Y,
            ["cells"] = grid,
            ["items"] = shown,
            ["player"] = PlayerSummary(player),
        };
    }

    /// <summary>One divination: `tool` "small" uncovers the tile, "big" the 3x3 block around it.</summary>
    private Dictionary<string, object?> DoSphereClick(Player player, Dictionary<string, object?>? args)
    {
        var game = _sphere;
        if (game == null || game.DivinationCount <= 0) return Error("No crystal sphere is open");
        if (args == null || !args.ContainsKey("x") || !args.ContainsKey("y"))
            return Error("sphere_click requires 'x' and 'y'");
        var x = Convert.ToInt32(args["x"]);
        var y = Convert.ToInt32(args["y"]);
        var big = args.TryGetValue("tool", out var t) && (t?.ToString() ?? "").ToLowerInvariant() == "big";
        var cells = SphereCells(game);
        if (cells == null || x < 0 || y < 0 || x >= cells.GetLength(0) || y >= cells.GetLength(1))
            return Error($"No such tile ({x}, {y})");
        var cell = cells[x, y];
        // the screen only lets a covered tile be clicked
        if (!cell.IsHidden) return Error("That tile is already uncovered");
        try
        {
            game.SetTool(big
                ? MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType.Big
                : MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType.Small);
            // Off this thread: the last divination pays out the rewards, and a
            // card or relic among them stops to ask.
            var click = Task.Run(() => game.CellClicked(cell));
            for (int i = 0; i < 300; i++)
            {
                _syncCtx.Pump();
                if (_cardSelector.HasPending || _potionWait != null || _cardSelector.HasPendingReward
                    || _pendingBundles != null) break;
                if (click.IsCompleted && (SphereOpen || _parkedTask == null || _parkedTask.IsCompleted)) break;
                Thread.Sleep(5);
            }
            _syncCtx.Pump();
            if (!SphereOpen) _sphere = null;
        }
        catch (Exception ex) { return Error($"sphere_click failed: {ex.Message}"); }
        WaitForActionExecutor();
        JoinParkedTask();
        return DetectDecisionPoint();
    }

    private static bool HasSacrifice(IReadOnlyList<CardRewardAlternative>? alts) =>
        alts != null && alts.Any(a => a.OptionId == "SACRIFICE");

    /// <summary>
    /// A card reward's buttons. The game's own builder refuses more than two
    /// (Skip + Reroll + Sacrifice throws, i.e. Driftwood with Pael's Wing), so on
    /// failure the relic-added ones are collected from the hook directly; Skip
    /// and Reroll are read from the reward's own flags elsewhere.
    /// </summary>
    private static IReadOnlyList<CardRewardAlternative>? RewardAlternatives(CardReward? reward)
    {
        if (reward == null) return null;
        try { return CardRewardAlternative.Generate(reward); }
        catch
        {
            try
            {
                var list = new List<CardRewardAlternative>();
                MegaCrit.Sts2.Core.Hooks.Hook.ModifyCardRewardAlternatives(
                    reward.Player.RunState, reward.Player, reward, list);
                return list;
            }
            catch { return null; }
        }
    }

    /// <summary>The extra buttons on a card reward, beyond Skip and Reroll (which have their own fields).</summary>
    private static List<Dictionary<string, object?>>? AlternativeList(IReadOnlyList<CardRewardAlternative>? alts)
    {
        var rows = alts?.Where(a => a.OptionId != "Skip" && a.OptionId != "REROLL" && a.OptionId != "SACRIFICE")
            .Select(a => new Dictionary<string, object?>
            {
                ["option_id"] = a.OptionId,
                ["title"] = SafeCall(() => a.Title?.GetFormattedText()),
            }).ToList();
        return rows?.Count > 0 ? rows : null;
    }

    /// <summary>
    /// Press one of a card reward's extra buttons (Reroll, Pael's Wing's
    /// Sacrifice, ...) by its option id, wherever the reward came from.
    /// </summary>
    private Dictionary<string, object?> DoCardRewardAlternative(Player player, string? optionId)
    {
        if (string.IsNullOrEmpty(optionId)) return Error("card_reward_alternative requires 'option_id'");
        if (_cardSelector.HasPendingReward)
        {
            // an event's reward: the game is waiting on the selector, answer it
            if (!_cardSelector.ResolveRewardAlternative(optionId))
                return Error($"This card reward has no alternative '{optionId}'");
            Thread.Sleep(50);
            _syncCtx.Pump();
            WaitForActionExecutor();
            JoinParkedTask();
            return DetectDecisionPoint();
        }
        if (_pendingCardReward == null) return Error("No pending card reward");
        var reward = _pendingCardReward;
        var alt = RewardAlternatives(reward)?.FirstOrDefault(a =>
            string.Equals(a.OptionId, optionId, StringComparison.OrdinalIgnoreCase));
        if (alt == null) return Error($"This card reward has no alternative '{optionId}'");
        try
        {
            // off this thread: an alternative can hand over a relic, which asks
            var task = Task.Run(() => alt.OnSelect());
            for (int i = 0; i < 300 && !task.IsCompleted; i++)
            {
                _syncCtx.Pump();
                if (_cardSelector.HasPending || _potionWait != null || _cardSelector.HasPendingReward) break;
                Thread.Sleep(5);
            }
            if (!task.IsCompleted) _parkedTask = task;
            _syncCtx.Pump();
        }
        catch (Exception ex) { return Error($"Card reward alternative failed: {ex.Message}"); }
        // Reroll leaves the (new) cards on offer; the others close the reward.
        if (alt.AfterSelected == MegaCrit.Sts2.Core.Entities.Rewards.PostAlternateCardRewardAction.EndSelectionAndCompleteReward
            || alt.AfterSelected == MegaCrit.Sts2.Core.Entities.Rewards.PostAlternateCardRewardAction.EndSelectionAndDoNotCompleteReward)
            _pendingCardReward = _queuedCardRewards.Count > 0 ? _queuedCardRewards.Dequeue() : null;
        return DetectDecisionPoint();
    }

    private void CollectDeferredGold()
    {
        if (_deferredGold.Count == 0) return;
        foreach (var gold in _deferredGold)
        {
            try { gold.SelectUnsynchronized().GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch (Exception ex) { Log($"Collect gold: {ex.Message}"); }
        }
        _deferredGold.Clear();
    }

    private Dictionary<string, object?> DoRelicReward(Player player, bool take)
    {
        if (_potionWait != null && _offeredRelic != null) return AnswerPotionWait(take);
        if (_pendingRelicRewards.Count > 0)
        {
            var reward = _pendingRelicRewards[0];
            _pendingRelicRewards.RemoveAt(0);
            try
            {
                if (take) { reward.SelectUnsynchronized().GetAwaiter().GetResult(); _syncCtx.Pump(); }
                else reward.OnSkipped();
            }
            catch (Exception ex) { Log($"Relic reward ({(take ? "take" : "skip")}): {ex.Message}"); }
            return DetectDecisionPoint();
        }
        if (_treasureRelicPending && _runState?.CurrentRoom is TreasureRoom chest)
            return FinishTreasure(chest, take);
        return Error("No pending relic reward");
    }

    private Dictionary<string, object?> RelicRewardState(Player player, RelicModel? relic, int remaining)
    {
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "relic_reward",
            ["context"] = RunContext(),
            ["relic"] = relic == null ? null : RelicInfo(relic),
            ["remaining"] = remaining,
            ["player"] = PlayerSummary(player),
        };
    }

    private Dictionary<string, object?> RelicInfo(RelicModel r)
    {
        var vars = new Dictionary<string, object?>();
        try { foreach (var dv in r.DynamicVars.Values) vars[dv.Name] = (int)dv.BaseValue; } catch { }
        // `vars` are the relic's canonical values; the live counter is a
        // separate thing and was not exported at all. It is the whole
        // state of several relics -- Girya's lifts remaining, Pumpkin
        // Candle's combats before it goes out, Ink Bottle's progress --
        // and the game shows it on the relic for exactly that reason.
        int? counter = null;
        try { if (r.ShowCounter) counter = r.DisplayAmount; } catch { }
        return new Dictionary<string, object?>
        {
            ["id"] = r.Id.ToString(),
            ["name"] = _loc.Relic(r.Id.Entry),
            ["description"] = _loc.Bilingual("relics", r.Id.Entry + ".description"),
            ["vars"] = vars.Count > 0 ? vars : null,
            ["counter"] = counter,
            // Disabled / used-up relics stay on the bar; without this
            // a spent relic reads the same as a live one.
            ["status"] = SafeCall(() => r.Status.ToString()),
            ["used_up"] = SafeCall(() => (bool?)r.IsUsedUp),
            ["rarity"] = SafeCall(() => r.Rarity.ToString()),
            ["stack"] = SafeCall(() => (int?)r.StackCount),
        };
    }

    private Dictionary<string, object?> AnswerPotionWait(bool take)
    {
        _potionTake = take;
        var wait = _potionWait;
        wait?.Set();
        for (int i = 0; i < 500 && _potionWait == wait; i++) Thread.Sleep(1);
        Thread.Sleep(50);
        _syncCtx.Pump();
        WaitForActionExecutor();
        JoinParkedTask();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSkipPotionReward(Player player)
    {
        if (_potionWait != null) return AnswerPotionWait(false);
        if (_pendingPotionRewards.Count == 0) return Error("No pending potion reward");
        var reward = _pendingPotionRewards[0];
        _pendingPotionRewards.RemoveAt(0);
        try { reward.OnSkipped(); } catch (Exception ex) { Log($"Skip potion reward: {ex.Message}"); }
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> SpecialRewardState(Player player)
    {
        var c = _pendingSpecialReward!.GetType().GetField("_card", NonPublic)
            ?.GetValue(_pendingSpecialReward) as CardModel;
        var cards = new List<Dictionary<string, object?>>();
        if (c != null)
        {
            var stats = new Dictionary<string, object?>();
            try { foreach (var dv in c.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
            var kws = c.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
            cards.Add(new Dictionary<string, object?>
            {
                ["index"] = 0,
                ["id"] = c.Id.ToString(),
                ["name"] = _loc.Card(c.Id.Entry),
                ["cost"] = c.EnergyCost?.GetResolved() ?? 0,
                ["type"] = c.Type.ToString(),
                ["rarity"] = c.Rarity.ToString(),
                ["description"] = _loc.Bilingual("cards", c.Id.Entry + ".description"),
                ["stats"] = stats.Count > 0 ? stats : null,
                ["keywords"] = kws?.Count > 0 ? kws : null,
                ["upgraded"] = c.IsUpgraded,
                ["after_upgrade"] = GetUpgradedInfo(c),
                ["x"] = CardExtras(c),
            });
        }
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "card_reward",
            ["context"] = RunContext(),
            ["cards"] = cards,
            ["can_skip"] = true,
            // one named card, take it or leave it -- not a choice of three
            ["special"] = true,
            ["can_reroll"] = false,
            ["more_card_rewards"] = _queuedSpecialRewards.Count + _queuedCardRewards.Count
                                    + (_pendingCardReward != null ? 1 : 0),
            ["gold_earned"] = player.Gold - _goldBeforeCombat,
            ["player"] = PlayerSummary(player),
        };
    }

    private Dictionary<string, object?> PotionRewardState(Player player)
    {
        var potion = (_offeredPotion ?? _pendingPotionRewards[0]).Potion;
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "potion_reward",
            ["context"] = RunContext(),
            ["potion"] = potion == null ? null : PotionInfo(potion, -1),
            ["remaining"] = _offeredPotion != null ? 1 : _pendingPotionRewards.Count,
            ["gold_earned"] = player.Gold - _goldBeforeCombat,
            ["player"] = PlayerSummary(player),
        };
    }

    /// <summary>Card facts beyond its printed numbers; all of them are on screen.</summary>
    private static Dictionary<string, object?> CardExtras(CardModel c)
    {
        var x = new Dictionary<string, object?>();
        void Put(string key, Func<object?> f) { try { var v = f(); if (v != null) x[key] = v; } catch { } }
        Put("base_cost", () => c.EnergyCost?.Canonical);
        Put("cost_x", () => c.EnergyCost?.CostsX == true ? true : null);
        Put("upgradable", () => c.IsUpgradable);
        Put("upgrade_level", () => c.CurrentUpgradeLevel);
        Put("max_upgrade_level", () => c.MaxUpgradeLevel);
        Put("removable", () => c.IsRemovable);
        Put("tags", () => { var t = c.Tags?.Select(k => k.ToString()).Where(k => k != "None").ToList(); return t?.Count > 0 ? t : null; });
        Put("replay", () => c.BaseReplayCount != 0 ? c.BaseReplayCount : null);
        Put("retain_this_turn", () => c.ShouldRetainThisTurn ? true : null);
        Put("sly_this_turn", () => c.IsSlyThisTurn ? true : null);
        Put("exhaust_on_next_play", () => c.ExhaustOnNextPlay ? true : null);
        Put("turn_end_in_hand_effect", () => c.HasTurnEndInHandEffect ? true : null);
        return x;
    }

    private Dictionary<string, object?> PowerInfo(PowerModel pw)
    {
        var vars = new Dictionary<string, object?>();
        try { foreach (var dv in pw.DynamicVars.Values) vars[dv.Name] = (int)dv.BaseValue; } catch { }
        return new Dictionary<string, object?>
        {
            ["id"] = pw.Id.Entry,
            ["name"] = _loc.Power(pw.Id.Entry),
            ["description"] = _loc.Bilingual("powers", pw.Id.Entry + ".description"),
            ["amount"] = pw.Amount,
            // buff or debuff as it currently stands (some flip with the sign)
            ["type"] = SafeCall(() => pw.TypeForCurrentAmount.ToString()),
            ["stack_type"] = SafeCall(() => pw.StackType.ToString()),
            ["vars"] = vars.Count > 0 ? vars : null,
        };
    }

    /// <summary>The move this enemy performed most recently, from the combat log.</summary>
    private static string? LastMoveOf(Creature e)
    {
        try
        {
            return CombatManager.Instance.History.Entries
                .OfType<MegaCrit.Sts2.Core.Combat.History.Entries.MonsterPerformedMoveEntry>()
                .LastOrDefault(m => m.Monster == e.Monster)?.Move?.Id;
        }
        catch { return null; }
    }

    /// <summary>
    /// Turn structure and running counts for the fight. The counts come from the
    /// game's own combat log, which is what its cards and powers read ("if you
    /// played 3 attacks this turn", "for each card exhausted this combat").
    /// </summary>
    private Dictionary<string, object?> CombatInfo(Player player, ICombatState? cs, PlayerCombatState? pcs)
    {
        var info = new Dictionary<string, object?>();
        try
        {
            info["turn"] = pcs?.TurnNumber ?? 0;
            info["phase"] = pcs?.Phase.ToString();
            info["play_pile_count"] = pcs?.PlayPile?.Cards?.Count ?? 0;
            info["max_hand"] = CardPile.MaxCardsInHand;
            info["encounter"] = (cs as CombatState)?.Encounter?.Id.Entry;
            info["encounter_weak"] = (cs as CombatState)?.Encounter?.IsWeak;
            info["escaped"] = (cs as CombatState)?.EscapedCreatures?.Count ?? 0;
            var allies = (cs as CombatState)?.Allies?.Where(a => a != null && a != player.Creature && a.IsAlive)
                .Select(a => new Dictionary<string, object?>
                {
                    ["name"] = a.Name, ["hp"] = a.CurrentHp, ["max_hp"] = a.MaxHp, ["block"] = a.Block,
                }).ToList();
            if (allies?.Count > 0) info["allies"] = allies;

            var turn = new Dictionary<string, int>();
            var fight = new Dictionary<string, int>();
            void Add(string key, bool thisTurn, int n = 1)
            {
                fight[key] = fight.TryGetValue(key, out var a) ? a + n : n;
                if (thisTurn) turn[key] = turn.TryGetValue(key, out var b) ? b + n : n;
            }
            foreach (var entry in CombatManager.Instance.History.Entries)
            {
                bool now = cs != null && entry.HappenedThisTurn(cs);
                switch (entry)
                {
                    case MegaCrit.Sts2.Core.Combat.History.Entries.CardPlayFinishedEntry cp:
                        Add("cards_played", now);
                        var kind = cp.CardPlay.Card.Type.ToString().ToLowerInvariant();
                        Add((kind == "status" ? "statuses" : kind + "s") + "_played", now);
                        break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.CardDrawnEntry: Add("cards_drawn", now); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.CardDiscardedEntry: Add("cards_discarded", now); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.CardExhaustedEntry: Add("cards_exhausted", now); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.CardGeneratedEntry: Add("cards_generated", now); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.EnergySpentEntry es: Add("energy_spent", now, es.Amount); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.PotionUsedEntry: Add("potions_used", now); break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.BlockGainedEntry bg:
                        if (bg.Receiver == player.Creature) Add("block_gained", now, bg.Amount);
                        break;
                    case MegaCrit.Sts2.Core.Combat.History.Entries.DamageReceivedEntry dr:
                        if (dr.Receiver == player.Creature)
                        {
                            Add("damage_taken", now, dr.Result.UnblockedDamage);
                            if (dr.Result.UnblockedDamage > 0) Add("times_damaged", now);
                        }
                        else Add("damage_dealt", now, dr.Result.UnblockedDamage);
                        break;
                }
            }
            info["this_turn"] = turn;
            info["this_combat"] = fight;
        }
        catch (Exception ex) { info["error"] = ex.GetType().Name + ": " + ex.Message; }
        return info;
    }

    private Dictionary<string, object?> PotionInfo(PotionModel p, int index)
    {
        var pvars = new Dictionary<string, object?>();
        try { foreach (var dv in p.DynamicVars.Values) pvars[dv.Name] = (int)dv.BaseValue; } catch { }
        return new Dictionary<string, object?>
        {
            ["index"] = index,
            ["name"] = _loc.Potion(p.Id.Entry),
            ["description"] = _loc.Bilingual("potions", p.Id.Entry + ".description"),
            ["vars"] = pvars.Count > 0 ? pvars : null,
            ["target_type"] = p.TargetType.ToString(),
            // Whether the game would let this be used here. Potions with
            // PotionUsage.AnyTime work outside combat (Foul Potion is
            // thrown at a merchant), and some carry their own check, so
            // a client cannot infer this from the decision alone.
            ["usage"] = p.Usage.ToString(),
            ["can_use"] = index >= 0 && CanUsePotion(p),
        };
    }

    private Dictionary<string, object?> DoChooseOption(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("option_index"))
            return Error("choose_option requires 'option_index'");

        var optionIndex = Convert.ToInt32(args["option_index"]);
        Log($"Choosing option {optionIndex}");

        // Dispatch based on ROOM TYPE (not event state) to avoid cross-contamination
        if (_runState?.CurrentRoom is RestSiteRoom restSiteRoom)
        {
            Log($"Rest site: choosing option {optionIndex}");
            try
            {
                // Run on background thread so Smith card selection can pause
                var task = Task.Run(() => RunManager.Instance.RestSiteSynchronizer.ChooseLocalOption(optionIndex));
                _parkedTask = task;
                for (int i = 0; i < PollIters; i++)
                {
                    _syncCtx.Pump();
                    if (_cardSelector.HasPending) break;
                    // a rest can hand over a potion or relic (Tiny Mailbox), and
                    // with the reward questions on that parks the task too;
                    // not watching for it cost 3.7 s of timeouts per such rest
                    if (_potionWait != null) break;
                    if (task.IsCompleted) break;
                    Thread.Sleep(PollMs);
                }
                if (_cardSelector.HasPending || _potionWait != null)
                {
                    WaitForActionExecutor();
                    return DetectDecisionPoint();
                }
                if (!task.IsCompleted) task.Wait(2000);
                _syncCtx.Pump();
            }
            catch (Exception ex)
            {
                Log($"Rest site ChooseLocalOption failed: {ex.Message}");
            }

            // Let the room say whether the rest is over. Forcing to map here
            // unconditionally threw away Miniature Tent, whose whole effect is
            // "you may choose any number of options": the game models that with
            // the ShouldDisableRemainingRestSiteOptions hook (the Tent returns
            // false, everything else defaults to true), so after a choice the
            // remaining options are either cleared or disabled, and RestSiteState
            // already moves to the map in both cases.
            if (!_cardSelector.HasPending)
            {
                Log("Rest site: option chosen, settling before re-reading the room");
                WaitForActionExecutor();
                _syncCtx.Pump();
                Settle(200);
                _syncCtx.Pump();
                WaitForActionExecutor();
                return DetectDecisionPoint();
            }
        }
        // For events — use EventSynchronizer
        // Run Chosen() on a background thread so card selections can pause
        else if (_runState?.CurrentRoom is EventRoom)
        {
            var eventSync = RunManager.Instance.EventSynchronizer;
            var localEvent = eventSync?.GetLocalEvent();
            if (localEvent != null && !localEvent.IsFinished)
            {
                var options = localEvent.CurrentOptions;
                var optCountBefore = options?.Count ?? 0;
                if (options != null && optionIndex >= 0 && optionIndex < options.Count)
                {
                    try
                    {
                        _eventOptionChosen = true;
                        _lastEventOptionCount = options.Count;
                        // Run on thread pool so GetSelectedCards/GetSelectedCardReward can block
                        var task = Task.Run(() => options[optionIndex].Chosen());
                        _parkedTask = task;
                        for (int i = 0; i < PollIters; i++)
                        {
                            _syncCtx.Pump();
                            if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward) break;
                            if (_pendingBundles != null) break;
                            if (task.IsCompleted) break;
                            Thread.Sleep(PollMs);
                        }
                        if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward || _pendingBundles != null)
                        {
                            WaitForActionExecutor();
                            return DetectDecisionPoint();
                        }
                        if (!task.IsCompleted) task.Wait(2000);
                        _syncCtx.Pump();
                    }
                    catch (Exception ex) { Log($"Event choose: {ex.Message}"); }
                }

                // Note: do NOT force-finish on `optCountAfter == optCountBefore`. Events can
                // legitimately stay interactive with the same option count (Slippery Bridge
                // Hold On loops until Overcome is chosen, #59). Trust IsFinished and let the
                // next DetectDecisionPoint return the current options for the next choice.
            }
        }

        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoLeaveRoom(Player player)
    {
        Log("Leaving room");
        try { RunManager.Instance.ProceedFromTerminalRewardsScreen().GetAwaiter().GetResult(); }
        catch { }
        _syncCtx.Pump();
        WaitForActionExecutor();

        // If still in a non-combat room, force to map
        var room = _runState?.CurrentRoom;
        if (room is RestSiteRoom || room is MerchantRoom || room is EventRoom || room is TreasureRoom)
        {
            Log("Force leaving non-combat room to map");
            try
            {
                RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult();
                _syncCtx.Pump();
                WaitForActionExecutor();
            }
            catch (Exception ex) { Log($"Force leave: {ex.Message}"); }
        }
        return DetectDecisionPoint();
    }

    /// <summary>
    /// Headless mode skips Godot transition callbacks that normally trigger between-act healing
    /// (AncientEventModel.BeforeEventStarted). Replicates the original sts2.dll formula:
    ///   healAmount = MaxHp - CurrentHp  (i.e. heal to full)
    ///   if Ascension >= 2: healAmount *= 0.8
    /// No-op if the engine already healed (missingHp &lt;= 0), so this is safe alongside any
    /// future engine path that does fire the callback.
    /// Adapted from PR #83 commit cf75bec by @tianyumyum.
    /// </summary>
    private void HealBetweenActs()
    {
        if (_runState == null) return;
        var player = _runState.Players[0];
        if (player.Creature == null) return;

        var currentHp = player.Creature.CurrentHp;
        var maxHp = player.Creature.MaxHp;
        var missingHp = maxHp - currentHp;
        if (missingHp <= 0) return;

        decimal healAmount = missingHp;
        if (RunManager.Instance.HasAscension((AscensionLevel)2))
            healAmount *= 0.8m;

        var newHp = currentHp + (int)Math.Ceiling(healAmount);
        if (newHp > maxHp) newHp = maxHp;
        SetField(player.Creature, "_currentHp", newHp);
        Log($"Between-act heal: {currentHp} → {newHp} (missing={missingHp}, ascension2+={RunManager.Instance.HasAscension((AscensionLevel)2)})");
    }

    private Dictionary<string, object?> DoProceed(Player player)
    {
        Log("Proceeding");

        // Check if we need to move to next act (boss defeated)
        var room = _runState?.CurrentRoom;
        if (room is CombatRoom combatRoom && combatRoom.RoomType == RoomType.Boss)
        {
            if (combatRoom.IsPreFinished || !CombatManager.Instance.IsInProgress)
            {
                // Final act boss → victory (same rule as DetectPostCombatState, #81).
                if (_runState != null && _runState.CurrentActIndex >= 2)
                {
                    Log($"Final boss defeated via Proceed (Act {_runState.CurrentActIndex + 1}), reporting victory");
                    return GameOverState(true);
                }
                RunManager.Instance.EnterNextAct().GetAwaiter().GetResult();
                WaitForActionExecutor();
                HealBetweenActs();
                return DetectDecisionPoint();
            }
        }

        RunManager.Instance.ProceedFromTerminalRewardsScreen().GetAwaiter().GetResult();
        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    #endregion

    #region Decision Point Detection

    /// <summary>The current decision state (used after a memento restore).</summary>
    public Dictionary<string, object?> CurrentState() => DetectDecisionPoint();

    /// <summary>Why a memento snapshot cannot be taken now (null if it can): a
    /// background game task is waiting on an answer, and a restore cannot rewind
    /// a running task.</summary>
    public string? MementoBlocker()
    {
        if (_cardSelector.HasPending) return "a card selection is pending";
        if (_cardSelector.HasPendingReward) return "a card reward selection is pending";
        if (_potionWait != null) return "a potion/relic question is pending";
        if (_pendingBundles != null) return "a bundle selection is pending";
        if (SphereOpen) return "the crystal sphere is open";
        if (_parkedTask != null && !_parkedTask.IsCompleted) return "a background game task is running";
        return null;
    }

    /// <summary>Before Memento.Restore: end whatever a rollout left waiting (a card
    /// selection's background task), so nothing keeps running against the
    /// restored state.</summary>
    public void ReleasePendingForRestore()
    {
        SynchronizationContext.SetSynchronizationContext(_syncCtx);
        if (_cardSelector.HasPending) _cardSelector.CancelPending();
        _syncCtx.Pump();
        JoinParkedTask(1000);
        _syncCtx.Pump();
    }

    /// <summary>After Memento.Restore: restart the turn loop on the game's sync context and settle.</summary>
    public Dictionary<string, object?> AfterMementoRestore()
    {
        SynchronizationContext.SetSynchronizationContext(_syncCtx);
        Memento.RestartTurnLoop();
        _syncCtx.Pump();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DetectDecisionPoint()
    {
        if (_runState == null)
            return Error("No run in progress");

        var player = _runState.Players[0];

        // Check game over (death)
        if (player.Creature != null && player.Creature.IsDead)
        {
            return GameOverState(false);
        }

        // An event (or any offered reward set) is blocked on a potion that
        // does not fit: that question comes before whatever the room shows.
        if (_potionWait != null && _offeredPotion != null)
            return PotionRewardState(player);
        if (_potionWait != null && _offeredRelic != null)
            return RelicRewardState(player, _offeredRelic.Relic, 1);
        if (SphereOpen)
            return CrystalSphereState(player);

        // Check if there's a pending bundle selection (Scroll Boxes: pick 1 of N packs)
        if (_pendingBundles != null && _pendingBundleTcs != null && !_pendingBundleTcs.Task.IsCompleted)
        {
            var bundles = _pendingBundles.Select((bundle, i) => new Dictionary<string, object?>
            {
                ["index"] = i,
                ["cards"] = bundle.Select(card =>
                {
                    var stats = new Dictionary<string, object?>();
                    try { foreach (var dv in card.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
                    var bkws = card.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
                    return new Dictionary<string, object?>
                    {
                        ["name"] = _loc.Card(card.Id.Entry),
                        ["cost"] = card.EnergyCost?.GetResolved() ?? 0,
                        ["type"] = card.Type.ToString(),
                        ["rarity"] = card.Rarity.ToString(),
                        ["description"] = _loc.Bilingual("cards", card.Id.Entry + ".description"),
                        ["stats"] = stats.Count > 0 ? stats : null,
                        ["keywords"] = bkws?.Count > 0 ? bkws : null,
                    };
                }).ToList(),
            }).ToList();

            return new Dictionary<string, object?>
            {
                ["type"] = "decision",
                ["decision"] = "bundle_select",
                ["context"] = RunContext(),
                ["bundles"] = bundles,
                ["player"] = PlayerSummary(player),
            };
        }

        // Check if there's a pending card reward from event (GetSelectedCardReward blocking)
        if (_cardSelector.HasPendingReward)
        {
            var rewardCards = _cardSelector.PendingRewardCards!;
            var cards = rewardCards.Select((cr, i) =>
            {
                var stats = new Dictionary<string, object?>();
                try { foreach (var dv in cr.Card.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
                var rrkws = cr.Card.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["id"] = cr.Card.Id.ToString(),
                    ["name"] = _loc.Card(cr.Card.Id.Entry),
                    ["cost"] = cr.Card.EnergyCost?.GetResolved() ?? 0,
                    ["type"] = cr.Card.Type.ToString(),
                    ["rarity"] = cr.Card.Rarity.ToString(),
                    ["description"] = _loc.Bilingual("cards", cr.Card.Id.Entry + ".description"),
                    ["stats"] = stats.Count > 0 ? stats : null,
                    ["keywords"] = rrkws?.Count > 0 ? rrkws : null,
                    // Reward cards can arrive already upgraded -- CardFactory
                    // rolls for it at CurrentActIndex * 0.125 (A10) for every
                    // non-rare -- and `stats` silently reflects that while the
                    // flag was absent, so a client saw an upgraded card's
                    // numbers labelled as a base card. The deck listing, the
                    // hand and card_select options all carry this already.
                    ["upgraded"] = cr.Card.IsUpgraded,
                    ["after_upgrade"] = GetUpgradedInfo(cr.Card),
                    ["x"] = CardExtras(cr.Card),
                };
            }).ToList();

            return new Dictionary<string, object?>
            {
                ["type"] = "decision",
                ["decision"] = "card_reward",
                ["context"] = RunContext(),
                ["cards"] = cards,
                ["can_skip"] = _cardSelector.PendingRewardAlternatives == null
                    || _cardSelector.PendingRewardAlternatives.Any(a => a.OptionId == "Skip" || a.OptionId == "SACRIFICE"),
                ["can_reroll"] = _cardSelector.PendingRewardAlternatives?.Any(a => a.OptionId == "REROLL") ?? false,
                ["alternatives"] = AlternativeList(_cardSelector.PendingRewardAlternatives),
                ["skip_is_sacrifice"] = HasSacrifice(_cardSelector.PendingRewardAlternatives),
                ["from_event"] = true,
                ["player"] = PlayerSummary(_runState!.Players[0]),
            };
        }

        // Check if there's a pending card selection (upgrade, remove, transform, start-of-turn powers)
        checkCardSelect:
        if (_cardSelector.HasPending && _cardSelector.PendingOptions != null)
        {
            var opts = _cardSelector.PendingOptions.Select((card, i) =>
            {
                var stats = new Dictionary<string, object?>();
                try { foreach (var dv in card.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
                var selkws = card.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["id"] = card.Id.ToString(),
                    ["name"] = _loc.Card(card.Id.Entry),
                    ["cost"] = card.EnergyCost?.GetResolved() ?? 0,
                    ["type"] = card.Type.ToString(),
                    ["rarity"] = card.Rarity.ToString(),
                    ["upgraded"] = card.IsUpgraded,
                    ["stats"] = stats.Count > 0 ? stats : null,
                    ["description"] = _loc.Bilingual("cards", card.Id.Entry + ".description"),
                    ["keywords"] = selkws?.Count > 0 ? selkws : null,
                    ["after_upgrade"] = GetUpgradedInfo(card),
                    ["x"] = CardExtras(card),
                };
            }).ToList();

            return new Dictionary<string, object?>
            {
                ["type"] = "decision",
                ["decision"] = "card_select",
                ["context"] = RunContext(),
                ["cards"] = opts,
                ["min_select"] = _cardSelector.PendingMinSelect,
                ["max_select"] = _cardSelector.PendingMaxSelect,
                ["player"] = PlayerSummary(player),
            };
        }

        // A potion reward waiting on a full belt comes first: answering it
        // (or discarding a potion, which lands back here) does not disturb
        // the card reward behind it.
        if (_pendingRelicRewards.Count > 0)
            return RelicRewardState(player, _pendingRelicRewards[0].Relic, _pendingRelicRewards.Count);
        CollectDeferredGold();

        if (_pendingPotionRewards.Count > 0)
            return PotionRewardState(player);

        if (_pendingSpecialReward != null)
            return SpecialRewardState(player);

        // Check if there's a pending card reward
        if (_pendingCardReward != null)
        {
            return CardRewardState(player, _runState.CurrentRoom as CombatRoom);
        }

        // Check if RunManager reports game over (victory)
        if (RunManager.Instance.IsGameOver)
        {
            return GameOverState(true);
        }

        var room = _runState.CurrentRoom;

        // Map room — need to select a node
        if (room is MapRoom || room == null)
        {
            return MapSelectState();
        }

        // Combat room
        if (room is CombatRoom combatRoom)
        {
            // With Task.Yield() patched, combat init should be synchronous
            _syncCtx.Pump();
            WaitForActionExecutor();

            // Re-check for pending card selections AFTER pump (BUG-024: start-of-turn effects
            // like Tools of Trade create card selections during Pump, AFTER the initial HasPending check)
            if (_cardSelector.HasPending && _cardSelector.PendingOptions != null)
            {
                goto checkCardSelect;  // Jump back to card_select handling
            }

            if (CombatManager.Instance.IsInProgress && IsPlayPhase())
            {
                // Nothing alive, but the combat has not closed: either the fight
                // is finishing, or a boss is between phases and about to come
                // back. Handing that out as a play phase is a trap -- the client
                // sees playable cards and every targeted play is rejected
                // ("still in hand after action"): 2,914 of 2,988 such rejections
                // in one 84k-episode run, 2,019 of them on the act 3 boss floor,
                // each one costing the episode. Pump it out instead.
                if (!HasLiveEnemies())
                {
                    for (int i = 0; i < 40; i++)
                    {
                        _syncCtx.Pump();
                        Thread.Sleep(5);
                        if (!CombatManager.Instance.IsInProgress)
                            return DetectPostCombatState(player, combatRoom);
                        if (HasLiveEnemies()) break;       // revived / next phase
                        if (SelectionPending()) break;     // a prompt owns the turn
                    }
                }
                return CombatPlayState(player);
            }
            if (!CombatManager.Instance.IsInProgress || (player.Creature != null && player.Creature.IsDead))
            {
                return DetectPostCombatState(player, combatRoom);
            }
            // Fallback: brief wait
            for (int i = 0; i < 20; i++)
            {
                _syncCtx.Pump();
                Thread.Sleep(5);
                if (IsPlayPhase()) return CombatPlayState(player);
                if (!CombatManager.Instance.IsInProgress) return DetectPostCombatState(player, combatRoom);
            }
            return CombatPlayState(player);
        }

        // Event room
        if (room is EventRoom eventRoom)
        {
            // The Fake Merchant stocks its own inventory and is driven by a
            // merchant screen, so it reports no options and would otherwise be
            // skipped with its six relics unsold. Present it as a shop while
            // anything is still stocked; `leave_room` ends it like a real shop.
            var eventShop = ActiveInventory();
            if (eventShop != null && eventShop.RelicEntries.Any(e => e.IsStocked))
                return ShopState(eventShop, player);
            return EventChoiceState(eventRoom);
        }

        // Rest site
        if (room is RestSiteRoom restRoom)
        {
            return RestSiteState(restRoom);
        }

        // Merchant/Shop
        if (room is MerchantRoom merchantRoom)
        {
            return ShopState(merchantRoom.GetLocalInventory(), player);
        }

        // Treasure room
        if (room is TreasureRoom treasureRoom)
        {
            return TreasureState(treasureRoom);
        }

        // Fallback
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "unknown",
            ["context"] = RunContext(),
            ["room_type"] = room?.GetType().Name,
            ["message"] = "Unknown room type or state",
        };
    }

    private Dictionary<string, object?> MapSelectState()
    {
        var map = _runState?.Map;
        if (map == null)
        {
            Log("Map is null, generating...");
            try
            {
                RunManager.Instance.GenerateMap().GetAwaiter().GetResult();
                _syncCtx.Pump();
                map = _runState?.Map;
            }
            catch (Exception ex)
            {
                Log($"GenerateMap failed: {ex.Message}");
            }
            if (map == null)
                return Error("No map available");
        }
        var currentCoord = _runState!.CurrentMapCoord;

        List<Dictionary<string, object?>> choices;
        if (currentCoord.HasValue)
        {
            var currentPoint = map.GetPoint(currentCoord.Value);
            if (currentPoint == null)
            {
                Log($"GetPoint returned null for coord ({currentCoord.Value.col},{currentCoord.Value.row}), falling back to start");
                // Current coord is invalid (stale after forced room transition); treat as no position
                choices = new List<Dictionary<string, object?>>();
                var sp = map.StartingMapPoint;
                if (sp?.Children != null)
                {
                    foreach (var child in sp.Children)
                    {
                        choices.Add(new Dictionary<string, object?>
                        {
                            ["col"] = (int)child.coord.col,
                            ["row"] = (int)child.coord.row,
                            ["type"] = child.PointType.ToString(),
                        });
                    }
                }
            }
            else
            {
                choices = (currentPoint.Children ?? Enumerable.Empty<MapPoint>())
                    .Select(child => new Dictionary<string, object?>
                    {
                        ["col"] = (int)child.coord.col,
                        ["row"] = (int)child.coord.row,
                        ["type"] = child.PointType.ToString(),
                    })
                    .ToList();
            }
        }
        else
        {
            // Starting point — pick from starting row
            var startPoint = map.StartingMapPoint;
            choices = new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["col"] = (int)startPoint.coord.col,
                    ["row"] = (int)startPoint.coord.row,
                    ["type"] = startPoint.PointType.ToString(),
                }
            };
            // Add all children of start point as well since we can travel to them
            if (startPoint.Children != null)
            {
                foreach (var child in startPoint.Children)
                {
                    choices.Add(new Dictionary<string, object?>
                    {
                        ["col"] = (int)child.coord.col,
                        ["row"] = (int)child.coord.row,
                        ["type"] = child.PointType.ToString(),
                    });
                }
            }
        }

        // The whole act graph, not just the next hop. Only `currentPoint.Children`
        // was exported, so a client could see the 1-3 adjacent rooms and nothing
        // beyond them -- route planning ("elite now for the relic, rest before
        // the boss") is impossible without the graph, and the data was already
        // sitting in _runState.Map. Nodes carry their children by coord, so the
        // client can walk paths itself.
        var mapNodes = new List<Dictionary<string, object?>>();
        try
        {
            foreach (var p in map.GetAllMapPoints())
            {
                mapNodes.Add(new Dictionary<string, object?>
                {
                    ["col"] = (int)p.coord.col,
                    ["row"] = (int)p.coord.row,
                    ["type"] = p.PointType.ToString(),
                    ["children"] = (p.Children ?? Enumerable.Empty<MapPoint>())
                        .Select(ch => new List<int> { (int)ch.coord.col, (int)ch.coord.row })
                        .ToList(),
                });
            }
        }
        catch (Exception ex) { Log($"map graph export failed: {ex.Message}"); }

        Dictionary<string, object?>? BossNode(MapPoint? bp) => bp == null ? null
            : new Dictionary<string, object?>
            {
                ["col"] = (int)bp.coord.col,
                ["row"] = (int)bp.coord.row,
                ["type"] = bp.PointType.ToString(),
            };

        var mapInfo = new Dictionary<string, object?>
        {
            ["rows"] = SafeCall(() => map.GetRowCount()),
            ["cols"] = SafeCall(() => map.GetColumnCount()),
            ["current"] = currentCoord.HasValue
                ? new Dictionary<string, object?>
                {
                    ["col"] = (int)currentCoord.Value.col,
                    ["row"] = (int)currentCoord.Value.row,
                }
                : null,
            ["boss"] = SafeCall(() => BossNode(map.BossMapPoint)),
            // Ascension 10's DoubleBoss adds a second boss to the final act only.
            ["second_boss"] = SafeCall(() => BossNode(map.SecondBossMapPoint)),
            ["nodes"] = mapNodes,
        };

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "map_select",
            ["map"] = mapInfo,
            ["context"] = RunContext(),
            ["choices"] = choices,
            ["player"] = PlayerSummary(_runState!.Players[0]),
            ["act"] = _runState.CurrentActIndex + 1,
            ["act_name"] = _loc.Act(_runState.Act?.Id.Entry ?? "OVERGROWTH"),
            ["floor"] = _runState.ActFloor,
        };
    }

    // STS2_FAST_SETTLE=1: a fixed post-action wait ends as soon as the game is
    // quiet (no parked task, executor idle) instead of always sleeping the full
    // time. For replays (search restores); off by default.
    private static readonly bool FastSettle = Environment.GetEnvironmentVariable("STS2_FAST_SETTLE") == "1";
    // Task polling loops: same ~1 s cap either way, finer polls in fast mode.
    private static readonly int PollMs = FastSettle ? 1 : 10;
    private static readonly int PollIters = FastSettle ? 1000 : 100;
    private void Settle(int maxMs)
    {
        if (!FastSettle) { Thread.Sleep(maxMs); return; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs)
        {
            _syncCtx.Pump();
            var p = _parkedTask;
            var busy = (p != null && !p.IsCompleted) || RunManager.Instance.ActionExecutor.IsRunning;
            if (!busy) break;
            Thread.Sleep(1);
        }
    }
    private Dictionary<string, object?> CombatPlayState(Player player)
    {
        var pcs = player.PlayerCombatState;
        var combatState = CombatManager.Instance.DebugOnlyGetState();

        // Track last known HP for accurate game_over reporting (BUG-005)
        if (player.Creature != null && player.Creature.CurrentHp > 0)
            _lastKnownHp = player.Creature.CurrentHp;

        // Alive enemies in the same order play_card's AnyEnemy targeting uses, so
        // damage_by_target[i].target_index aligns with the target_index clients pass.
        var aliveEnemiesForTargeting = combatState?.Enemies?
            .Where(e => e != null && e.IsAlive).ToList() ?? new();

        var hand = pcs?.Hand?.Cards?.Select((c, i) =>
        {
            // Export the *currently resolved* stat values, not the card base: refresh the
            // DynamicVar previews (mirrors NCard.UpdateVisuals) so damage reflects Strength/Weak,
            // block reflects Frail, calculateddamage reflects current Block, etc. ClearPreview
            // resets PreviewValue to BaseValue, and only damage/block/calculated vars override it,
            // so reading PreviewValue uniformly is safe. Issues #65 #69 #70 #71 #74 #75.
            var stats = new Dictionary<string, object?>();
            try
            {
                c.DynamicVars.ClearPreview();
                c.UpdateDynamicVarPreview(
                    MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.Normal,
                    c.CurrentTarget, c.DynamicVars);
                foreach (var dv in c.DynamicVars.Values)
                {
                    stats[dv.Name.ToLowerInvariant()] = (int)dv.PreviewValue;
                }
                // Restore the live card to base state. UpdateDynamicVarPreview mutates the
                // card's preview (and for self-cost cards like Momentum Strike, leaving it in
                // preview state corrupts the subsequent PlayCardAction — card stays in hand).
                c.DynamicVars.ClearPreview();
            }
            catch { }

            // Per-target resolved damage for attack cards: the scalar `stats` above use the
            // card's CurrentTarget, but a single value can't capture target-specific modifiers
            // (Vulnerable #60, Slow #77) or conditional hit counts (Dismantle #78, X-cost
            // Whirlwind #82). Re-run the preview per enemy via MultiCreatureTargeting, the same
            // path the game uses to draw multi-target previews, and read the resolved vars.
            List<Dictionary<string, object?>>? damageByTarget = null;
            if (c.Type == CardType.Attack && aliveEnemiesForTargeting.Count > 0
                && (c.TargetType == TargetType.AnyEnemy || c.TargetType == TargetType.AllEnemies))
            {
                damageByTarget = new List<Dictionary<string, object?>>();
                for (int ti = 0; ti < aliveEnemiesForTargeting.Count; ti++)
                {
                    var tgt = aliveEnemiesForTargeting[ti];
                    try
                    {
                        c.DynamicVars.ClearPreview();
                        c.UpdateDynamicVarPreview(
                            MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.MultiCreatureTargeting,
                            tgt, c.DynamicVars);
                        var tstats = new Dictionary<string, object?>();
                        foreach (var dv in c.DynamicVars.Values)
                            tstats[dv.Name.ToLowerInvariant()] = (int)dv.PreviewValue;

                        // Per-hit damage = calculateddamage (override cards) or damage.
                        int? perHit = tstats.TryGetValue("calculateddamage", out var cdv) && cdv is int cdi && cdi > 0
                            ? cdi
                            : (tstats.TryGetValue("damage", out var dv2) && dv2 is int di ? di : (int?)null);
                        // Hit count: explicit `repeat` var if present, else for X-cost attacks
                        // the hit count is the current X (= available energy), e.g. Whirlwind (#82).
                        int repeat = tstats.TryGetValue("repeat", out var rv) && rv is int ri && ri > 0 ? ri : 1;
                        if (repeat == 1 && c.EnergyCost?.CostsX == true && pcs != null)
                            repeat = pcs.Energy;
                        // Dismantle hits twice when the target is Vulnerable (#78). The doubled
                        // hit count lives in Dismantle.OnPlay, not in any DynamicVar preview or
                        // the Hook.ModifyAttackHitCount path (which needs an AttackCommand we
                        // don't have at preview time), so it's special-cased by card entry.
                        if (repeat == 1 && c.Id.Entry == "DISMANTLE" && tgt.Powers != null
                            && tgt.Powers.Any(p => p?.Id.Entry == "VULNERABLE_POWER"))
                            repeat = 2;

                        var row = new Dictionary<string, object?>
                        {
                            ["target_index"] = ti,
                            ["name"] = _loc.Monster(tgt.Monster?.Id.Entry ?? "UNKNOWN"),
                        };
                        if (perHit != null) row["damage"] = perHit;
                        if (repeat > 1)
                        {
                            row["repeat"] = repeat;
                            if (perHit != null) row["total_damage"] = perHit * repeat;
                        }
                        damageByTarget.Add(row);
                    }
                    catch { }
                    finally { c.DynamicVars.ClearPreview(); }
                }
            }

            // Use CurrentStarCost (combat-modified) for UI/can_play; BaseStarCost ignores temporary reductions.
            var starCost = c.CurrentStarCost;
            var cardInfo = new Dictionary<string, object?>
            {
                ["index"] = i,
                ["id"] = c.Id.ToString(),
                ["name"] = _loc.Card(c.Id.Entry),
                ["cost"] = c.EnergyCost?.GetResolved() ?? 0,
                ["type"] = c.Type.ToString(),
                ["rarity"] = c.Rarity.ToString(),
                ["can_play"] = c.CanPlay(out _, out _),
                ["target_type"] = c.TargetType.ToString(),
                ["stats"] = stats.Count > 0 ? stats : null,
                ["description"] = _loc.Bilingual("cards", c.Id.Entry + ".description"),
            };
            if (starCost > 0)
            {
                cardInfo["star_cost"] = starCost;
                // BUG-007: Override can_play for star-cost cards when player lacks stars
                if (pcs != null && pcs.Stars < starCost)
                    cardInfo["can_play"] = false;
            }
            var kws = c.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
            if (kws?.Count > 0) cardInfo["keywords"] = kws;
            // The deck listing and every card_select option carry this; the hand
            // did not, so a client reading cards in hand saw no upgrade flag at
            // all (the upgraded *stats* came through, the flag was simply absent).
            cardInfo["upgraded"] = c.IsUpgraded;
            cardInfo["x"] = CardExtras(c);
            if (c.Enchantment != null)
            {
                cardInfo["enchantment"] = _loc.Bilingual("enchantments", c.Enchantment.Id.Entry + ".title");
                try { if (c.Enchantment.Amount != 0) cardInfo["enchantment_amount"] = c.Enchantment.Amount; } catch { }
            }
            if (c.Affliction != null)
            {
                cardInfo["affliction"] = _loc.Bilingual("afflictions", c.Affliction.Id.Entry + ".title");
                try { if (c.Affliction.Amount != 0) cardInfo["affliction_amount"] = c.Affliction.Amount; } catch { }
            }
            if (damageByTarget != null && damageByTarget.Count > 0)
                cardInfo["damage_by_target"] = damageByTarget;
            return cardInfo;
        }).ToList() ?? new();

        var playerCreatures = combatState?.PlayerCreatures?.ToList();

        var enemies = combatState?.Enemies?
            .Where(e => e != null && e.IsAlive)
            .Select((e, i) =>
            {
                // Extract detailed intent info
                var intents = new List<Dictionary<string, object?>>();
                try
                {
                    if (e.Monster?.NextMove?.Intents != null)
                    {
                        foreach (var intent in e.Monster.NextMove.Intents)
                        {
                            var intentInfo = new Dictionary<string, object?>
                            {
                                ["type"] = intent.IntentType.ToString(),
                            };
                            // Get damage for attack intents
                            if (intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent atk && playerCreatures != null)
                            {
                                try
                                {
                                    // For multi-hit attacks, expose per-hit `damage` (matching the
                                    // game's intent description, which pairs GetSingleDamage with
                                    // Repeat) plus an explicit `total_damage`. Reporting the total in
                                    // `damage` while also reporting `hits` let clients compute
                                    // damage*hits and double-count incoming damage (#67).
                                    var hits = atk.Repeats;
                                    if (hits > 1)
                                    {
                                        intentInfo["damage"] = atk.GetSingleDamage(playerCreatures, e);
                                        intentInfo["hits"] = hits;
                                        intentInfo["total_damage"] = atk.GetTotalDamage(playerCreatures, e);
                                    }
                                    else
                                    {
                                        intentInfo["damage"] = atk.GetTotalDamage(playerCreatures, e);
                                    }
                                }
                                catch { }
                            }
                            intents.Add(intentInfo);
                        }
                    }
                }
                catch { }

                // Enemy powers
                var ePowers = e.Powers?.Select(pw => PowerInfo(pw)).ToList();

                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["name"] = _loc.Monster(e.Monster?.Id.Entry ?? "UNKNOWN"),
                    ["hp"] = e.CurrentHp,
                    ["max_hp"] = e.MaxHp,
                    // Some states give a creature no meaningful HP number. The
                    // Waterfall Giant's about-to-blow state sets HP *and* max HP
                    // to 999,999,999 (the game hides the bar behind an infinity
                    // symbol) and Hardened Shell flips the same flag once its
                    // per-turn damage cap is spent. Both mean "hits on this
                    // creature do nothing right now", which reading the numbers
                    // alone reports as a brand-new full-health enemy.
                    ["hp_infinite"] = e.HpDisplay.IsInfinite(),
                    // ...and whether the HP numbers above still mean anything.
                    // Hardened Shell caps damage per turn, so its HP is real and
                    // only the cap is spent; the Waterfall Giant's 999,999,999
                    // is a placeholder the game itself refuses to draw.
                    ["hp_hidden"] = !e.HpDisplay.ShowsNumbers(),
                    ["block"] = e.Block,
                    ["intents"] = intents.Count > 0 ? intents : null,
                    ["intends_attack"] = e.Monster?.IntendsToAttack ?? false,
                    ["powers"] = ePowers?.Count > 0 ? ePowers : null,
                    // Which move the intent icons stand for. Two moves can show
                    // the same icons and differ in everything that matters (what
                    // the buff is, what follows), and many monsters cycle moves
                    // in a fixed order, so the id is what makes the pattern
                    // readable. Ids are the monster's own state ids, e.g.
                    // INCREASING_INTENSITY_MOVE; they are only unique per monster.
                    ["monster_id"] = e.Monster?.Id.Entry,
                    ["move"] = e.Monster?.NextMove?.Id,
                    ["last_move"] = LastMoveOf(e),
                    ["stunned"] = SafeCall(() => (bool?)e.IsStunned),
                    ["hittable"] = SafeCall(() => (bool?)e.IsHittable),
                    ["primary"] = SafeCall(() => (bool?)e.IsPrimaryEnemy),
                    ["spawned_this_turn"] = SafeCall(() => (bool?)e.Monster?.SpawnedThisTurn),
                    ["next"] = DescribeFollowUp(e.Monster?.NextMove),
                };
            }).ToList() ?? new();

        // Player powers/buffs
        var playerPowers = player.Creature?.Powers?.Select(PowerInfo).ToList();

        var result = new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "combat_play",
            ["context"] = RunContext(),
            ["round"] = combatState?.RoundNumber ?? 0,
            ["energy"] = pcs?.Energy ?? 0,
            ["max_energy"] = pcs?.MaxEnergy ?? 0,
            ["hand"] = hand,
            ["enemies"] = enemies,
            ["player"] = PlayerSummary(player),
            ["player_powers"] = playerPowers?.Count > 0 ? playerPowers : null,
            ["draw_pile_count"] = pcs?.DrawPile?.Cards?.Count ?? 0,
            ["discard_pile_count"] = pcs?.DiscardPile?.Cards?.Count ?? 0,
            // Counts alone cannot answer "is my Impervious still coming", which
            // is most of what pile tracking is for. Sorted by id deliberately:
            // the *contents* of a pile are public information, the draw *order*
            // is not, and DrawPile.Cards is in true draw order -- exporting it
            // raw would hand out information no player has.
            ["draw_pile"] = PileContents(pcs?.DrawPile?.Cards),
            ["discard_pile"] = PileContents(pcs?.DiscardPile?.Cards),
            // Exhausted cards are public too (the game has a button for the pile)
            // and are the difference between "not drawn yet" and "gone".
            ["exhaust_pile"] = PileContents(pcs?.ExhaustPile?.Cards),
            ["combat"] = CombatInfo(player, combatState, pcs),
        };

        // Character-specific mechanics
        try
        {
            // Defect: Orbs
            var orbQueue = pcs?.OrbQueue;
            if (orbQueue?.Orbs?.Count > 0)
            {
                result["orbs"] = orbQueue.Orbs.Select((orb, i) => new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["name"] = _loc.Bilingual("orbs", orb.Id.Entry + ".title"),
                    ["type"] = orb.GetType().Name.Replace("Orb", ""),
                    ["passive"] = (int)orb.PassiveVal,
                    ["evoke"] = (int)orb.EvokeVal,
                }).ToList();
                result["orb_slots"] = orbQueue.Capacity;
            }

            // Regent: Stars
            if (pcs != null && pcs.Stars >= 0 && player.Character?.Id.Entry == "REGENT")
            {
                result["stars"] = pcs.Stars;
            }

            // Necrobinder: Osty (minion)
            var osty = player.Osty;
            if (osty != null)
            {
                result["osty"] = new Dictionary<string, object?>
                {
                    ["name"] = _loc.Monster(osty.Monster?.Id.Entry ?? "OSTY"),
                    ["hp"] = osty.CurrentHp,
                    ["max_hp"] = osty.MaxHp,
                    ["block"] = osty.Block,
                    ["alive"] = osty.IsAlive,
                };
            }
            else if (player.Character?.Id.Entry == "NECROBINDER")
            {
                result["osty"] = new Dictionary<string, object?> { ["alive"] = false };
            }
        }
        catch (Exception ex)
        {
            Log($"Character-specific data: {ex.Message}");
        }

        return result;
    }

    private Dictionary<string, object?> DetectPostCombatState(Player player, CombatRoom combatRoom)
    {
        Log($"Post-combat: RoomType={combatRoom.RoomType}, IsPreFinished={combatRoom.IsPreFinished}");
        _syncCtx.Pump();

        // Generate rewards manually instead of using TestMode auto-accept
        if (_pendingRewards == null && !_rewardsProcessed)
        {
            _goldBeforeCombat = player.Gold;
            try
            {
                var rewardsSet = new RewardsSet(player).WithRewardsFromRoom(combatRoom);
                // build 23372702: GenerateWithoutOffering() now returns Task (void);
                // generated rewards live on rewardsSet.Rewards afterwards.
                rewardsSet.GenerateWithoutOffering().GetAwaiter().GetResult();
                var rewards = rewardsSet.Rewards;
                _syncCtx.Pump();

                // Auto-collect gold and potions, but present card choices to agent
                var cardRewards = new List<CardReward>();
                foreach (var reward in rewards)
                {
                    if (PotionRewardDecisions
                        && reward is MegaCrit.Sts2.Core.Rewards.PotionReward held
                        && !player.HasOpenPotionSlots)
                    {
                        _pendingPotionRewards.Add(held);
                        continue;
                    }
                    if (PotionRewardDecisions && reward is MegaCrit.Sts2.Core.Rewards.RelicReward relicReward)
                    {
                        _pendingRelicRewards.Add(relicReward);
                        continue;
                    }
                    if (PotionRewardDecisions && reward is GoldReward)
                    {
                        _deferredGold.Add(reward);
                        continue;
                    }
                    if (reward is MegaCrit.Sts2.Core.Rewards.SpecialCardReward special)
                    {
                        _queuedSpecialRewards.Enqueue(special);
                        continue;
                    }
                    if (reward is GoldReward || reward is MegaCrit.Sts2.Core.Rewards.RelicReward
                        || reward is MegaCrit.Sts2.Core.Rewards.PotionReward)
                    {
                        try { reward.SelectUnsynchronized().GetAwaiter().GetResult(); _syncCtx.Pump(); }
                        catch (Exception ex) { Log($"Auto-collect reward: {ex.Message}"); }
                    }
                    else if (reward is CardReward cr)
                    {
                        cardRewards.Add(cr);
                    }
                    else
                    {
                        Log($"UNHANDLED reward type dropped: {reward.GetType().Name}");
                        _droppedRewardTypes.Add(reward.GetType().Name);
                    }
                }

                if (cardRewards.Count > 0)
                {
                    _pendingCardReward = cardRewards[0];
                    foreach (var extra in cardRewards.Skip(1)) _queuedCardRewards.Enqueue(extra);
                    _pendingRewards = rewards;
                }
                if (_queuedSpecialRewards.Count > 0)
                {
                    _pendingSpecialReward = _queuedSpecialRewards.Dequeue();
                    _pendingRewards = rewards;
                }
                if (_pendingRelicRewards.Count > 0)
                {
                    _pendingRewards = rewards;
                    return RelicRewardState(player, _pendingRelicRewards[0].Relic, _pendingRelicRewards.Count);
                }
                CollectDeferredGold();
                if (_pendingPotionRewards.Count > 0)
                {
                    // non-null marks the rewards as generated, so coming back
                    // here after the potion is answered does not roll them again
                    _pendingRewards = rewards;
                    return PotionRewardState(player);
                }
                if (_pendingSpecialReward != null)
                    return SpecialRewardState(player);
                if (cardRewards.Count > 0)
                    return CardRewardState(player, combatRoom);

                _pendingRewards = null;
            }
            catch (Exception ex) { Log($"Generate rewards: {ex.Message}"); }
        }

        // No more pending rewards — proceed
        _pendingCardReward = null;
        _pendingRewards = null;
        _rewardsProcessed = true;

        // Boss → next act, OR final victory after the last act's boss (#81). Act index is
        // 0-based and STS2 has 3 acts (0/1/2); killing the Act-3 (index 2) boss has no next
        // act — EnterNextAct NREs and DetectDecisionPoint falls through to an empty
        // map_select. Report victory directly in that case.
        if (combatRoom.RoomType == RoomType.Boss)
        {
            if (_runState != null && _runState.CurrentActIndex >= 2)
            {
                Log($"Final boss defeated (Act {_runState.CurrentActIndex + 1}), reporting victory");
                return GameOverState(true);
            }
            Log("Boss defeated, entering next act");
            try
            {
                RunManager.Instance.EnterNextAct().GetAwaiter().GetResult();
                _syncCtx.Pump();
                WaitForActionExecutor();
                HealBetweenActs();
            }
            catch (Exception ex) { Log($"EnterNextAct: {ex.Message}"); }
            return DetectDecisionPoint();
        }

        // Normal → go to map
        ForceToMap();
        return MapSelectState();
    }

    private Dictionary<string, object?> CardRewardState(Player player, CombatRoom? combatRoom)
    {
        if (_pendingCardReward == null)
            return DetectPostCombatState(player, combatRoom ?? (_runState?.CurrentRoom as CombatRoom)!);

        var cards = _pendingCardReward.Cards.Select((c, i) =>
        {
            var stats = new Dictionary<string, object?>();
            try { foreach (var dv in c.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
            var crkws = c.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
            return new Dictionary<string, object?>
            {
                ["index"] = i,
                ["id"] = c.Id.ToString(),
                ["name"] = _loc.Card(c.Id.Entry),
                ["cost"] = c.EnergyCost?.GetResolved() ?? 0,
                ["type"] = c.Type.ToString(),
                ["rarity"] = c.Rarity.ToString(),
                ["description"] = _loc.Bilingual("cards", c.Id.Entry + ".description"),
                ["stats"] = stats.Count > 0 ? stats : null,
                ["keywords"] = crkws?.Count > 0 ? crkws : null,
                ["upgraded"] = c.IsUpgraded,
                ["after_upgrade"] = GetUpgradedInfo(c),
                    ["x"] = CardExtras(c),
            };
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "card_reward",
            ["context"] = RunContext(),
            ["cards"] = cards,
            ["can_skip"] = _pendingCardReward.CanSkip || HasSacrifice(RewardAlternatives(_pendingCardReward)),
            ["can_reroll"] = SafeCall(() => (bool?)_pendingCardReward.CanReroll) ?? false,
            ["alternatives"] = AlternativeList(RewardAlternatives(_pendingCardReward)),
            // With Pael's Wing, declining the cards IS the sacrifice: plain Skip
            // is the same thing minus the relic progress, so skip_card_reward
            // presses Sacrifice whenever the reward carries it.
            ["skip_is_sacrifice"] = HasSacrifice(RewardAlternatives(_pendingCardReward)),
            // how many more card rewards follow this one
            ["more_card_rewards"] = _queuedCardRewards.Count,
            ["gold_earned"] = _runState!.Players[0].Gold - _goldBeforeCombat,
            ["player"] = PlayerSummary(_runState!.Players[0]),
        };
    }

    /// <summary>
    /// Leave the current event without choosing anything and go to the map.
    /// For training setups that replace the opening Neow choice with their own
    /// start (sts2-rl practice decks): the run continues exactly as if the
    /// event had finished. Refused outside an event room.
    /// </summary>
    public Dictionary<string, object?> LeaveEvent()
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            if (_runState.CurrentRoom is not EventRoom) return Error("Not in an event");
            Log("LeaveEvent: leaving the current event for the map");
            _eventOptionChosen = false;
            ForceToMap();
            return _runState.CurrentRoom is MapRoom ? MapSelectState() : DetectDecisionPoint();
        }
        catch (Exception ex) { return ErrorWithTrace("LeaveEvent failed", ex); }
    }

    private void ForceToMap()
    {
        try
        {
            RunManager.Instance.ProceedFromTerminalRewardsScreen().GetAwaiter().GetResult();
            _syncCtx.Pump();
        }
        catch { }

        if (_runState?.CurrentRoom is not MapRoom)
        {
            try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch (Exception ex) { Log($"ForceToMap: {ex.Message}"); }
        }
    }

    private Dictionary<string, object?> EventChoiceState(EventRoom eventRoom)
    {
        var localEvent = RunManager.Instance.EventSynchronizer?.GetLocalEvent();
        _syncCtx.Pump();

        // Reset the choice-tracking flag once we re-export the event state. Earlier this
        // block force-finished events whose option count was unchanged, but that incorrectly
        // killed legitimate loops like Slippery Bridge Hold On (#59). Rely on IsFinished
        // instead and let DetectDecisionPoint show the current options for the next choice.
        if (_eventOptionChosen) _eventOptionChosen = false;

        // If event is finished, proceed to map
        if (localEvent == null || localEvent.IsFinished)
        {
            Log($"Event {localEvent?.GetType().Name ?? "null"} finished, proceeding");
            try
            {
                RunManager.Instance.ProceedFromTerminalRewardsScreen().GetAwaiter().GetResult();
                _syncCtx.Pump();
            }
            catch { }
            // Force to map if still in event room
            if (_runState?.CurrentRoom is EventRoom)
            {
                try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
                catch { }
            }
            return _runState?.CurrentRoom is MapRoom ? MapSelectState() : DetectDecisionPoint();
        }

        var currentOptions = localEvent.CurrentOptions;
        if (currentOptions == null || currentOptions.Count == 0)
        {
            Log($"Event {localEvent.GetType().Name} has no options, auto-skipping");
            try { RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult(); _syncCtx.Pump(); }
            catch { }
            return MapSelectState();
        }

        var options = currentOptions
            .Select((opt, i) =>
            {
                // Try to resolve title via loc tables
                string? title = null;
                if (opt.Title != null)
                {
                    var t = _loc.Bilingual(opt.Title.LocTable, opt.Title.LocEntryKey);
                    // Check if we actually found a translation (not just the key echoed back)
                    if (t != opt.Title.LocEntryKey)
                        title = t;
                }
                // Fallback: try to extract option ID from the key and look up as relic/card/potion
                if (title == null && opt.TextKey != null)
                {
                    // TextKey like "NEOW.pages.INITIAL.options.STONE_HUMIDIFIER" → extract "STONE_HUMIDIFIER"
                    var parts = opt.TextKey.Split('.');
                    var optionId = parts.Length > 0 ? parts[^1] : opt.TextKey;
                    // Try relic, then card, then just use the optionId
                    var relic = _loc.Relic(optionId);
                    if (relic != optionId + ".title")
                        title = relic;
                    else
                    {
                        var card = _loc.Card(optionId);
                        if (card != optionId + ".title")
                            title = card;
                        else
                            title = optionId.Replace("_", " ");
                    }
                }
                title ??= $"option_{i}";

                // Description: try loc table first
                string? optDesc = null;
                if (opt.Description != null && !string.IsNullOrEmpty(opt.Description.LocEntryKey))
                {
                    var d = _loc.Bilingual(opt.Description.LocTable, opt.Description.LocEntryKey);
                    if (d != opt.Description.LocEntryKey)
                        optDesc = d;
                }
                // Fallback: try relic/card description
                if (optDesc == null && opt.TextKey != null)
                {
                    var parts = opt.TextKey.Split('.');
                    var optionId = parts.Length > 0 ? parts[^1] : opt.TextKey;
                    var rd = _loc.Bilingual("relics", optionId + ".description");
                    if (rd != optionId + ".description")
                        optDesc = rd;
                }

                // Extract vars: try event's own DynamicVars first, then relic
                Dictionary<string, object?>? optVars = null;
                try
                {
                    // Event's DynamicVars (covers Gold, HpLoss, Heal, etc.)
                    if (localEvent.DynamicVars?.Values != null)
                    {
                        optVars = new Dictionary<string, object?>();
                        foreach (var dv in localEvent.DynamicVars.Values)
                            optVars[dv.Name] = (int)dv.BaseValue;
                    }
                }
                catch { }
                // Also try relic vars (for Neow options)
                if (opt.TextKey != null)
                {
                    try
                    {
                        var parts = opt.TextKey.Split('.');
                        var optionId = parts.Length > 0 ? parts[^1] : opt.TextKey;
                        var relicModel = ModelDb.GetById<RelicModel>(new ModelId("RELIC", optionId));
                        if (relicModel != null)
                        {
                            optVars ??= new Dictionary<string, object?>();
                            var mutable = relicModel.ToMutable();
                            foreach (var dv in mutable.DynamicVars.Values)
                                optVars[dv.Name] = (int)dv.BaseValue;
                        }
                    }
                    catch { }
                }

                // `RandomCard` (Slippery Bridge / Overcome) carries a *deck index*, but the
                // description template `{RandomCard}` should render that deck card's name. Resolve
                // it to the localized name so clients can substitute it (#58). Scoped to this var
                // name on purpose: other card vars (e.g. Wood Carvings' BirdCard/ToricCard) index
                // a transform-target pool, not the deck, so a generic rule would mis-resolve them.
                if (optVars != null && optVars.TryGetValue("RandomCard", out var rcVal) && rcVal is int rcIdx)
                {
                    try
                    {
                        var deck = _runState?.Players?[0]?.Deck?.Cards;
                        if (deck != null && rcIdx >= 0 && rcIdx < deck.Count && deck[rcIdx] != null)
                            optVars["RandomCard"] = _loc.Card(deck[rcIdx].Id.Entry);
                    }
                    catch { }
                }

                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    ["title"] = title,
                    ["description"] = optDesc,
                    ["text_key"] = opt.TextKey,
                    ["is_locked"] = opt.IsLocked,
                    // An option already taken on this page reports WasChosen=true while
                    // IsLocked stays false. Events such as Crystal Sphere keep offering
                    // their spent options and never report finished, so without these a
                    // programmatic client cannot tell a live option from an inert one.
                    ["was_chosen"] = opt.WasChosen,
                    ["is_proceed"] = opt.IsProceed,
                    ["vars"] = optVars?.Count > 0 ? optVars : null,
                };
            }).ToList();

        // Resolve event name — try ancients table first (for Neow), then events
        var eventEntry = localEvent.Id?.Entry ?? localEvent.GetType().Name.ToUpperInvariant();
        var eventName = _loc.Bilingual("ancients", eventEntry + ".title");
        if (eventName == eventEntry + ".title")
            eventName = _loc.Event(eventEntry);

        // Resolve event description, suppress if key not found
        string? eventDesc = null;
        if (localEvent.Description != null)
        {
            var d = _loc.Bilingual(localEvent.Description.LocTable, localEvent.Description.LocEntryKey);
            if (d != localEvent.Description.LocEntryKey)
                eventDesc = d;
        }

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "event_choice",
            ["context"] = RunContext(),
            ["event_name"] = eventName,
            ["event_id"] = eventEntry,
            ["description"] = eventDesc,
            ["options"] = options,
            ["player"] = PlayerSummary(_runState!.Players[0]),
        };
    }

    private Dictionary<string, object?> RestSiteState(RestSiteRoom restRoom)
    {
        var options = restRoom.Options;
        var player = _runState!.Players[0];

        if (options == null || options.Count == 0)
        {
            // Options empty = choice already made (synchronizer cleared them), go to map
            Log("Rest site: options empty, proceeding to map");
            ForceToMap();
            return MapSelectState();
        }
        // Or kept but disabled, which is how the game ends a rest for a player
        // without Miniature Tent. Without this the client would be handed a menu
        // where nothing is selectable.
        if (options.All(o => !o.IsEnabled))
        {
            Log("Rest site: no option still enabled, proceeding to map");
            ForceToMap();
            return MapSelectState();
        }

        var optionList = options.Select((opt, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["option_id"] = opt.OptionId,
            ["name"] = opt.GetType().Name,
            ["is_enabled"] = opt.IsEnabled,
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "rest_site",
            ["context"] = RunContext(),
            ["options"] = optionList,
            ["player"] = PlayerSummary(player),
        };
    }

    /// <summary>
    /// The shop decision, built from an inventory rather than a room: the Fake
    /// Merchant event stocks a MerchantInventory of its own and is driven by a
    /// merchant screen in the real game, so headless saw an event with no options
    /// and skipped straight to the map -- six relics for sale, silently gone.
    /// </summary>
    /// <summary>
    /// The inventory the player can currently buy from: a shop room's, or the
    /// Fake Merchant event's own. Everything that spends gold goes through here
    /// so the event's stock behaves exactly like a shop's.
    /// </summary>
    private MerchantInventory? ActiveInventory()
    {
        if (_runState?.CurrentRoom is MerchantRoom merchantRoom)
            return merchantRoom.GetLocalInventory();
        if (_runState?.CurrentRoom is EventRoom)
            return (RunManager.Instance.EventSynchronizer?.GetLocalEvent()
                    as MegaCrit.Sts2.Core.Models.Events.FakeMerchant)?.Inventory;
        return null;
    }

    private Dictionary<string, object?> ShopState(MerchantInventory? inv, Player player)
    {
        if (inv == null) { ForceToMap(); return MapSelectState(); }

        var cards = inv.CharacterCardEntries.Concat(inv.ColorlessCardEntries)
            .Select((e, i) =>
            {
                var card = e.CreationResult?.Card;
                var entry = card?.Id.Entry ?? "?";
                var stats = new Dictionary<string, object?>();
                int cardCost = 0;
                try
                {
                    if (card != null)
                    {
                        cardCost = card.EnergyCost?.GetResolved() ?? 0;
                        // The shop entry's card can have uninitialized DynamicVars (stats: null
                        // while after_upgrade is populated, #68). Read base stats from a fresh
                        // ModelDb clone at the card's current upgrade level, like GetUpgradedInfo.
                        var fresh = ModelDb.GetById<CardModel>(card.Id).ToMutable();
                        for (int u = 0; u < card.CurrentUpgradeLevel; u++)
                        {
                            fresh.UpgradeInternal();
                            fresh.FinalizeUpgradeInternal();
                        }
                        foreach (var dv in fresh.DynamicVars.Values)
                            stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue;
                    }
                }
                catch { }
                var shopkws = card?.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
                return new Dictionary<string, object?>
                {
                    ["index"] = i,
                    // The shop entry carried a localized name and no id, so a
                    // client had to resolve the card through its display string.
                    ["id"] = card?.Id.ToString(),
                    ["name"] = _loc.Card(entry),
                    ["upgraded"] = card?.IsUpgraded ?? false,
                    ["type"] = card?.Type.ToString() ?? "?",
                    ["rarity"] = card?.Rarity.ToString() ?? "?",
                    ["card_cost"] = cardCost,
                    ["description"] = _loc.Bilingual("cards", entry + ".description"),
                    ["stats"] = stats.Count > 0 ? stats : null,
                    ["keywords"] = shopkws?.Count > 0 ? shopkws : null,
                    ["after_upgrade"] = card != null ? GetUpgradedInfo(card) : null,
                    ["x"] = card != null ? CardExtras(card) : null,
                    ["cost"] = e.Cost,
                    ["is_stocked"] = e.IsStocked,
                    ["on_sale"] = e.IsOnSale,
                };
            }).ToList();

        var relics = inv.RelicEntries.Select((e, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["name"] = _loc.Relic(e.Model?.Id.Entry ?? "?"),
            ["description"] = _loc.Bilingual("relics", (e.Model?.Id.Entry ?? "?") + ".description"),
            ["cost"] = e.Cost,
            ["is_stocked"] = e.IsStocked,
        }).ToList();

        var potions = inv.PotionEntries.Select((e, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["name"] = _loc.Potion(e.Model?.Id.Entry ?? "?"),
            ["description"] = _loc.Bilingual("potions", (e.Model?.Id.Entry ?? "?") + ".description"),
            ["cost"] = e.Cost,
            ["is_stocked"] = e.IsStocked,
        }).ToList();

        var removal = inv.CardRemovalEntry;

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "shop",
            ["context"] = RunContext(),
            ["cards"] = cards,
            ["relics"] = relics,
            ["potions"] = potions,
            // null once this shop's removal is spent, so clients only offer it when it can be bought
            ["card_removal_cost"] = removal != null && removal.IsStocked && !removal.Used ? removal.Cost : null,
            ["card_removal_used"] = removal?.Used ?? false,
            ["player"] = PlayerSummary(player),
        };
    }

    private Dictionary<string, object?> TreasureState(TreasureRoom treasureRoom)
    {
        // Treasure rooms give relics via TreasureRoomRelicSynchronizer
        Log("Treasure room — collecting rewards");

        WaitForActionExecutor();
        _syncCtx.Pump();

        // TreasureRoom.EnterInternal opens a relic-picking session (BeginRelicPicking) that the
        // headless must drive, otherwise (a) no relic is ever awarded and (b) the session stays
        // open so the NEXT treasure room's BeginRelicPicking throws "relic picking session while
        // one was already occurring!" (issue #56). Auto-pick the first offered relic: PickRelicLocally
        // enqueues a PickRelicAction whose execution awards the relic and ends the session
        // (OnPicked -> EndRelicVoting). An empty offer is closed with CompleteWithNoRelics.
        if (PotionRewardDecisions)
        {
            var offer = SafeCall(() => RunManager.Instance.TreasureRoomRelicSynchronizer?.CurrentRelics);
            if (offer != null && offer.Count > 0)
            {
                _treasureRelicPending = true;
                return RelicRewardState(_runState!.Players[0], offer[0], 1);
            }
        }
        return FinishTreasure(treasureRoom, true);
    }

    private Dictionary<string, object?> FinishTreasure(TreasureRoom treasureRoom, bool takeRelic)
    {
        _treasureRelicPending = false;
        try
        {
            var relicSync = RunManager.Instance.TreasureRoomRelicSynchronizer;
            if (relicSync?.CurrentRelics != null)
            {
                // The actual relic grant normally lives in the UI node's RelicsAwarded handler
                // (RelicCmd.Obtain per result), which is absent in headless. Capture the awarded
                // results, then grant them ourselves after the pick resolves (granting inside the
                // event — mid action-execution — risks re-entrancy).
                List<MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult>? awarded = null;
                Action<List<MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult>> capture = r => awarded = r;
                relicSync.RelicsAwarded += capture;
                try
                {
                    if (relicSync.CurrentRelics.Count > 0 && !takeRelic)
                    {
                        Log("Leaving the treasure relic");
                        relicSync.SkipRelicLocally();
                    }
                    else if (relicSync.CurrentRelics.Count > 0)
                    {
                        Log($"Picking treasure relic 0 of {relicSync.CurrentRelics.Count}");
                        relicSync.PickRelicLocally(0);
                    }
                    else
                    {
                        relicSync.CompleteWithNoRelics();
                    }
                    _syncCtx.Pump();
                    WaitForActionExecutor();
                    _syncCtx.Pump();
                }
                finally { relicSync.RelicsAwarded -= capture; }

                if (awarded != null)
                {
                    foreach (var res in awarded)
                    {
                        if (res.relic != null && res.player != null)
                            RelicCmd.Obtain(res.relic.ToMutable(), res.player).GetAwaiter().GetResult();
                    }
                    _syncCtx.Pump();
                    WaitForActionExecutor();
                    _syncCtx.Pump();
                }
            }
        }
        catch (Exception ex) { Log($"Treasure relic pick: {ex.Message}"); }

        try
        {
            treasureRoom.DoNormalRewards().GetAwaiter().GetResult();
            _syncCtx.Pump();
            treasureRoom.DoExtraRewardsIfNeeded().GetAwaiter().GetResult();
            _syncCtx.Pump();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("relic picking session"))
        {
            // BUG-013: Relic session conflict — wait for pending session then retry
            Log($"Relic session conflict, waiting and retrying: {ex.Message}");
            WaitForActionExecutor();
            _syncCtx.Pump();
            try
            {
                treasureRoom.DoNormalRewards().GetAwaiter().GetResult();
                _syncCtx.Pump();
                treasureRoom.DoExtraRewardsIfNeeded().GetAwaiter().GetResult();
                _syncCtx.Pump();
            }
            catch (Exception retryEx) { Log($"Treasure rewards retry failed: {retryEx.Message}"); }
        }
        catch (Exception ex) { Log($"Treasure rewards: {ex.Message}"); }

        ForceToMap();
        return MapSelectState();
    }

    private Dictionary<string, object?> GameOverState(bool isVictory)
    {
        var player = _runState!.Players[0];
        var summary = PlayerSummary(player);
        // BUG-005: When player died, the engine resets HP to max. Use last known HP instead.
        if (!isVictory)
            summary["hp"] = _lastKnownHp > 0 ? 0 : (player.Creature?.CurrentHp ?? 0);
        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "game_over",
            ["context"] = RunContext(),
            ["victory"] = isVictory,
            ["player"] = summary,
            ["act"] = _runState.CurrentActIndex + 1,
            ["floor"] = _runState.ActFloor,
        };
    }

    #endregion

    #region Helpers

    private void WaitForActionExecutor()
    {
        try
        {
            // Ensure sync context is set for this thread
            SynchronizationContext.SetSynchronizationContext(_syncCtx);

            // Pump the synchronization context to execute any pending continuations
            _syncCtx.Pump();

            // Executor may stay "running" while the game awaits headless card selection / reward (e.g. Attack Potion).
            // Spinning here would time out and downstream code could mis-handle an in-flight potion use (BUG-026).
            if (_cardSelector.HasPending || _potionWait != null || SphereOpen || _cardSelector.HasPendingReward)
                return;

            var executor = RunManager.Instance.ActionExecutor;
            if (executor.IsRunning)
            {
                // Pump while waiting for executor
                int maxPumps = 1000;
                // An action that never reports completion must not cost the whole
                // timeout. CARD.HEADBUTT leaves CurrentlyRunningAction set forever
                // while the game is already back in play phase: measured over 8 runs,
                // every single timeout here was that same stuck PlayCardAction, and no
                // wait was ever still useful after 20ms. So once the game says it is
                // the player's turn and the in-flight action has not changed, stop
                // waiting -- there is nothing left to wait for.
                var stuckOn = executor.CurrentlyRunningAction;
                for (int i = 0; i < maxPumps; i++)
                {
                    _syncCtx.Pump();
                    if (!executor.IsRunning) break;
                    if (i >= 50 && IsPlayPhase()
                        && ReferenceEquals(stuckOn, executor.CurrentlyRunningAction)) break;
                    Thread.Sleep(1);
                }
            }
        }
        catch (Exception ex)
        {
            Log($"WaitForActionExecutor exception: {ex.Message}");
        }
    }

    private void SpinWaitForCombatStable()
    {
        int maxIterations = 200;
        for (int i = 0; i < maxIterations; i++)
        {
            _syncCtx.Pump();
            if (!CombatManager.Instance.IsInProgress) return;
            if (IsPlayPhase()) return;
            WaitForActionExecutor();
            if (IsPlayPhase() || !CombatManager.Instance.IsInProgress) return;
            Thread.Sleep(5);
        }
    }

    /// <summary>Compute what a card would look like after upgrading (stats + cost + description).</summary>
    /// <summary>
    /// A pile as sorted (id, upgraded) pairs -- contents without draw order.
    /// </summary>
    private static List<Dictionary<string, object?>>? PileContents(
        System.Collections.Generic.IEnumerable<CardModel>? cards)
    {
        if (cards == null) return null;
        try
        {
            return cards
                .Select(c => new Dictionary<string, object?>
                {
                    ["id"] = c.Id.ToString(),
                    ["upgraded"] = c.IsUpgraded,
                    // what can differ from the deck's copy of the same card
                    ["cost"] = c.EnergyCost?.GetResolved() ?? 0,
                    ["type"] = c.Type.ToString(),
                    ["enchantment"] = c.Enchantment != null
                        ? _loc.Bilingual("enchantments", c.Enchantment.Id.Entry + ".title") : null,
                    ["affliction"] = c.Affliction != null
                        ? _loc.Bilingual("afflictions", c.Affliction.Id.Entry + ".title") : null,
                })
                .OrderBy(d => (string?)d["id"], StringComparer.Ordinal)
                .ThenBy(d => (bool?)d["upgraded"])
                .ToList();
        }
        catch { return null; }
    }


    /// <summary>
    /// Relics whose AfterObtained parks forever under the headless harness.
    /// Measured, not guessed: each was given 70 s with the pumping hook and
    /// never returned (scripts/content_sweep.py --relics).
    /// </summary>
    private static readonly HashSet<string> PickupHazards = new()
    {
        "GLASS_EYE", "KALEIDOSCOPE", "LOST_COFFER", "NEOWS_BONES", "ORRERY",
    };

    /// <summary>
    /// Test support: attach an enchantment or affliction to one deck card.
    /// Card modifiers otherwise arrive only through specific events and relics,
    /// so there was no way to exercise them (we export `enchantment_amount` and
    /// had never seen it set by anything but Pael's Growth).
    /// </summary>
    public Dictionary<string, object?> ApplyModifier(Dictionary<string, System.Text.Json.JsonElement> args)
    {
        try
        {
            if (_runState == null) return Error("No run in progress");
            var player = _runState.Players[0];
            var cards = player.Deck.Cards.ToList();
            int index = args.TryGetValue("card_index", out var iEl) ? iEl.GetInt32() : 0;
            if (index < 0 || index >= cards.Count) return Error("card_index out of range");
            // The deck holds live mutable models already; ToMutable() on one of
            // those throws MutableModelException and would enchant a detached copy.
            var card = cards[index];
            decimal amount = args.TryGetValue("amount", out var aEl) ? aEl.GetInt32() : 1;

            if (args.TryGetValue("enchantment", out var eEl))
            {
                var id = eEl.GetString() ?? "";
                var model = ModelDb.GetById<EnchantmentModel>(new ModelId("ENCHANTMENT", id));
                if (model == null) return Error($"Unknown enchantment {id}");
                CardCmd.Enchant(model.ToMutable(), card, amount);
            }
            else if (args.TryGetValue("affliction", out var afEl))
            {
                var id = afEl.GetString() ?? "";
                var model = ModelDb.GetById<AfflictionModel>(new ModelId("AFFLICTION", id));
                if (model == null) return Error($"Unknown affliction {id}");
                CardCmd.Afflict(model.ToMutable(), card, amount).GetAwaiter().GetResult();
            }
            else
            {
                return Error("pass `enchantment` or `affliction`");
            }
            _syncCtx.Pump();
            return new Dictionary<string, object?>
            {
                ["type"] = "ok",
                ["card"] = _loc.Card(card.Id.Entry),
                ["enchantment"] = card.Enchantment?.Id.Entry,
                ["enchantment_amount"] = SafeCall(() => (int?)card.Enchantment?.Amount),
                ["affliction"] = card.Affliction?.Id.Entry,
                ["affliction_amount"] = SafeCall(() => (int?)card.Affliction?.Amount),
            };
        }
        catch (Exception ex) { return ErrorWithTrace("ApplyModifier failed", ex); }
    }

    /// <summary>
    /// Read one value that may throw on a half-initialized model, as null.
    /// Used by the map export: a map mid-generation can have a null boss point.
    /// </summary>
    private static T? SafeCall<T>(Func<T> f)
    {
        try { return f(); }
        catch { return default; }
    }

    private Dictionary<string, object?>? GetUpgradedInfo(CardModel card)
    {
        if (!card.IsUpgradable) return null;
        try
        {
            var clone = ModelDb.GetById<CardModel>(card.Id).ToMutable();
            // Apply existing upgrades first
            for (int i = 0; i < card.CurrentUpgradeLevel; i++)
            {
                clone.UpgradeInternal();
                clone.FinalizeUpgradeInternal();
            }
            // Apply one more upgrade
            clone.UpgradeInternal();
            clone.FinalizeUpgradeInternal();

            var stats = new Dictionary<string, object?>();
            try { foreach (var dv in clone.DynamicVars.Values) stats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }

            // Compare keywords before/after upgrade
            var oldKws = card.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToHashSet() ?? new();
            var newKws = clone.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToHashSet() ?? new();
            var addedKws = newKws.Except(oldKws).ToList();
            var removedKws = oldKws.Except(newKws).ToList();

            return new Dictionary<string, object?>
            {
                ["cost"] = clone.EnergyCost?.GetResolved() ?? 0,
                ["stats"] = stats.Count > 0 ? stats : null,
                ["description"] = _loc.Bilingual("cards", card.Id.Entry + ".description"),
                ["added_keywords"] = addedKws.Count > 0 ? addedKws : null,
                ["removed_keywords"] = removedKws.Count > 0 ? removedKws : null,
            };
        }
        catch { return null; }
    }

    private Dictionary<string, object?> PlayerSummary(Player player)
    {
        return new Dictionary<string, object?>
        {
            ["name"] = _loc.Bilingual("characters", (player.Character?.Id.Entry ?? "IRONCLAD") + ".title"),
            ["hp"] = player.Creature?.CurrentHp ?? 0,
            ["max_hp"] = player.Creature?.MaxHp ?? 0,
            ["block"] = player.Creature?.Block ?? 0,
            ["gold"] = player.Gold,
            ["relics"] = player.Relics?.Select(RelicInfo).ToList(),
            ["potions"] = player.Potions?.Select((p, i) =>
                p == null ? null : PotionInfo(p, i))
            .Where(x => x != null).Select(x => x!).ToList(),
            ["potion_slots"] = PotionSlots(player)?.Count ?? (player.Potions?.Count() ?? 0),
            ["deck_size"] = player.Deck?.Cards?.Count(c => c != null) ?? 0,
            ["deck"] = player.Deck?.Cards?.Where(c => c != null).Select(c =>
            {
                var dstats = new Dictionary<string, object?>();
                try { foreach (var dv in c.DynamicVars.Values) dstats[dv.Name.ToLowerInvariant()] = (int)dv.BaseValue; } catch { }
                var dkws = c.Keywords?.Where(k => k != CardKeyword.None).Select(k => k.ToString()).ToList();
                var dcard = new Dictionary<string, object?>
                {
                    ["id"] = c.Id.ToString(),
                    ["name"] = _loc.Card(c.Id.Entry),
                    ["cost"] = c.EnergyCost?.GetResolved() ?? 0,
                    ["type"] = c.Type.ToString(),
                    ["upgraded"] = c.IsUpgraded,
                    ["description"] = _loc.Bilingual("cards", c.Id.Entry + ".description"),
                    ["stats"] = dstats.Count > 0 ? dstats : null,
                    ["keywords"] = dkws?.Count > 0 ? dkws : null,
                    ["after_upgrade"] = GetUpgradedInfo(c),
                    ["x"] = CardExtras(c),
                };
                // Enchantment/affliction metadata, matching the combat hand export so clients
                // can see e.g. Slither applied to a deck card after an event (#76).
                if (c.Enchantment != null)
                {
                    dcard["enchantment"] = _loc.Bilingual("enchantments", c.Enchantment.Id.Entry + ".title");
                    try { if (c.Enchantment.Amount != 0) dcard["enchantment_amount"] = c.Enchantment.Amount; } catch { }
                }
                if (c.Affliction != null)
                {
                    dcard["affliction"] = _loc.Bilingual("afflictions", c.Affliction.Id.Entry + ".title");
                    try { if (c.Affliction.Amount != 0) dcard["affliction_amount"] = c.Affliction.Amount; } catch { }
                }
                return dcard;
            }).ToList(),
        };
    }

    /// <summary>Common context added to every decision point.</summary>
    private Dictionary<string, object?> RunContext()
    {
        if (_runState == null) return new();
        var ctx = new Dictionary<string, object?>
        {
            ["act"] = _runState.CurrentActIndex + 1,
            ["act_name"] = _loc.Act(_runState.Act?.Id.Entry ?? "OVERGROWTH"),
            ["floor"] = _runState.ActFloor,
            ["room_type"] = _runState.CurrentRoom?.RoomType.ToString(),
        };
        try
        {
            ctx["act_id"] = _runState.Act?.Id.Entry;
            ctx["total_floor"] = _runState.TotalFloor;
            ctx["ascension"] = _runState.AscensionLevel;
            // Events cannot repeat within a run, so what has been seen says
            // what an unknown room can still be.
            ctx["visited_events"] = _runState.VisitedEventIds.Select(id => id.Entry)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            // What the run has been through so far, by room kind, plus the
            // per-room record the game keeps for its run-history screen.
            var rooms = new Dictionary<string, int>();
            int turns = 0, dmg = 0;
            foreach (var point in _runState.MapPointHistory.SelectMany(act => act))
            {
                foreach (var room in point.Rooms)
                {
                    var key = room.RoomType.ToString();
                    rooms[key] = rooms.TryGetValue(key, out var n) ? n + 1 : 1;
                    turns += room.TurnsTaken;
                }
                foreach (var ps in point.PlayerStats) dmg += ps.DamageTaken;
            }
            ctx["rooms_visited"] = rooms;
            ctx["combat_turns_total"] = turns;
            ctx["damage_taken_total"] = dmg;
        }
        catch (Exception ex) { ctx["context_error"] = ex.GetType().Name; }
        // Reward kinds met this run that this host cannot present (cumulative).
        if (_droppedRewardTypes.Count > 0) ctx["dropped_rewards"] = _droppedRewardTypes.ToList();

        // Boss encounter info — use BossEncounter?.Id?.Entry
        try
        {
            var bossIdEntry = _runState.Act?.BossEncounter?.Id?.Entry;
            if (!string.IsNullOrEmpty(bossIdEntry))
            {
                var monsterKey = bossIdEntry.EndsWith("_BOSS") ? bossIdEntry[..^5] : bossIdEntry;
                // Handle special mappings
                if (monsterKey == "THE_KIN") monsterKey = "KIN_PRIEST";
                ctx["boss"] = new Dictionary<string, object?>
                {
                    ["id"] = bossIdEntry,
                    ["name"] = _loc.Monster(monsterKey),
                };
            }
        }
        catch { }

        return ctx;
    }

    private static void EnsureModelDbInitialized()
    {
        if (_modelDbInitialized) return;
        _modelDbInitialized = true;

        TestMode.IsOn = true;

        // The current engine requires mod discovery and assembly metadata even
        // for unmodded runs. TestMode skips filesystem/workshop mod loading.
        MegaCrit.Sts2.Core.Modding.ModManager.Initialize(
            new MegaCrit.Sts2.Core.Modding.ModManagerFileIo(), null, null).GetAwaiter().GetResult();
        MegaCrit.Sts2.Core.Modding.AssemblyInfo.Init();

        // Install inline sync context on main thread
        SynchronizationContext.SetSynchronizationContext(_syncCtx);

        // Initialize PlatformServices before anything touches PlatformUtil
        try
        {
            // Try to access PlatformUtil to trigger its static init
            // If it fails, it won't be available but most code checks SteamInitializer.Initialized
            var _ = MegaCrit.Sts2.Core.Platform.PlatformUtil.PrimaryPlatform;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] PlatformUtil init: {ex.Message}");
        }

        // Initialize SaveManager with a dummy profile for save/load support
        try { SaveManager.Instance.InitProfileId(0); }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] SaveManager.InitProfileId: {ex.Message}"); }

        // Initialize PrefsSave (FastMode etc.). build 23372702 reads PrefsSave.FastMode
        // from many gameplay paths (e.g. Slice.OnPlay anim delay); without this the
        // PrefsSave getter returns null and those paths NRE.
        try { SaveManager.Instance.InitPrefsDataForTest(); }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] SaveManager.InitPrefsDataForTest: {ex.Message}"); }

        // Install the Task.Yield patch but keep SuppressYield=false by default.
        // SuppressYield is toggled to true only during EndTurn to prevent boss fight deadlocks.
        PatchTaskYield();

        // Patch Cmd.Wait to be a no-op in headless mode.
        // Cmd.Wait(duration) is used for UI animations (e.g., PreviewCardPileAdd during
        // Vantom's Dismember move adding Wounds). In headless mode, these never complete
        // because there's no Godot scene tree, causing the ActionExecutor to deadlock.
        PatchCmdWait();

        // Patch TalkCmd.Play to a no-op (issue #64). Monster speech-bubble VFX during
        // moves (e.g. BygoneEffigy.WakeMove) NRE in headless and break the enemy turn.
        PatchTalkCmd();

        // Stand in for the presentation singletons. A headless run has no scene
        // tree, so NEventRoom/NAudioManager/NDebugAudioManager.Instance are null.
        // Most call sites use ?. and skip harmlessly; a few do not, and when one
        // of those sits *before* the gameplay in a method, the gameplay is lost:
        // Trial.Accept never reached SetEventState and the event was dead in both
        // options, and Jungle Maze's "Join Forces" threw on a debug sound effect
        // before PlayerCmd.GainGold, so the option silently paid nothing.
        PatchViewSingletons();

        // Initialize localization system (needed for events, cards, etc.)
        InitLocManager();

        var subtypes = MegaCrit.Sts2.Core.Models.AbstractModelSubtypes.All;
        int registered = 0, failed = 0;
        for (int i = 0; i < subtypes.Count; i++)
        {
            try
            {
                ModelDb.Inject(subtypes[i]);
                registered++;
            }
            catch (Exception ex)
            {
                failed++;
                // Only log first few failures to reduce noise
                if (failed <= 5)
                    Console.Error.WriteLine($"[WARN] Failed to register {subtypes[i].Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.Error.WriteLine($"[INFO] ModelDb: {registered} registered, {failed} failed out of {subtypes.Count}");

        // Progress now resolves character models, so register ModelDb first.
        SaveManager.Instance.InitProgressData();

        // The built-in test reward selector assumes every reward is taken.
        // Mirror leaving the reward screen after our explicit take/skip prompts
        // so skipped cards finish the set and its event continuation can resume.
        RewardsSet.testSelector = async set =>
        {
            var synchronizer = RunManager.Instance.RewardsSetSynchronizer;
            // relics first, so gold in the same set is collected after them
            foreach (var reward in set.Rewards.OrderBy(r => r is MegaCrit.Sts2.Core.Rewards.RelicReward ? 0 : 1).ToList())
            {
                if (reward is MegaCrit.Sts2.Core.Rewards.PotionReward pr
                    && _current != null && _current.AskAboutPotion(pr))
                    continue;                       // the client left it
                if (reward is MegaCrit.Sts2.Core.Rewards.RelicReward rr
                    && _current != null && _current.AskAboutRelic(rr))
                    continue;
                await synchronizer.SelectLocalReward(reward);
            }
            if (!synchronizer.IsRewardsSetCompleted(set))
                synchronizer.SkipLocalRewardsSet();
        };

        // Initialize net ID serialization cache (needed for combat actions)
        try
        {
            ModelIdSerializationCache.Init();
            Console.Error.WriteLine("[INFO] ModelIdSerializationCache initialized");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] ModelIdSerializationCache.Init: {ex.Message}");
        }
    }

    private Player? CreatePlayer(string characterName)
    {
        return characterName.ToLowerInvariant() switch
        {
            "ironclad" => Player.CreateForNewRun<Ironclad>(UnlockState.all, 1uL),
            "silent" => Player.CreateForNewRun<Silent>(UnlockState.all, 1uL),
            "defect" => Player.CreateForNewRun<Defect>(UnlockState.all, 1uL),
            "regent" => Player.CreateForNewRun<Regent>(UnlockState.all, 1uL),
            "necrobinder" => Player.CreateForNewRun<Necrobinder>(UnlockState.all, 1uL),
            _ => null
        };
    }

    private static void PatchCmdWait()
    {
        try
        {
            var harmony = new Harmony("sts2headless.cmdwait");
            // Find Cmd.Wait(float) — it's in MegaCrit.Sts2.Core.Commands namespace
            // Find Cmd type via CardPileCmd's assembly (both are in same namespace)
            var cmdPileType = typeof(MegaCrit.Sts2.Core.Commands.CardPileCmd);
            var cmdAsm = cmdPileType.Assembly;
            Type? cmdType = cmdAsm.GetType("MegaCrit.Sts2.Core.Commands.Cmd");
            // If not found by exact name, search by namespace + "Wait" method
            if (cmdType == null)
            {
                foreach (var t in cmdAsm.GetTypes())
                {
                    if (t.Namespace == "MegaCrit.Sts2.Core.Commands")
                    {
                        var waitM = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
                            .Where(m => m.Name == "Wait").ToList();
                        if (waitM.Count > 0)
                        {
                            cmdType = t;
                            Console.Error.WriteLine($"[INFO] Found Wait() in {t.FullName}");
                            break;
                        }
                    }
                }
            }
            if (cmdType != null)
            {
                var waitMethod = cmdType.GetMethod("Wait",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                    null, new[] { typeof(float) }, null);
                if (waitMethod != null)
                {
                    var prefix = typeof(YieldPatches).GetMethod(nameof(YieldPatches.CmdWaitPrefix),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (prefix != null)
                    {
                        harmony.Patch(waitMethod, new HarmonyMethod(prefix));
                        Console.Error.WriteLine("[INFO] Patched Cmd.Wait() to no-op (prevents boss fight deadlocks)");
                    }
                }
                else
                {
                    // Try to find any Wait method
                    var methods = cmdType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                        .Where(m => m.Name == "Wait").ToList();
                    foreach (var m in methods)
                    {
                        Console.Error.WriteLine($"[INFO] Found Cmd.Wait({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})");
                        var prefix = typeof(YieldPatches).GetMethod(nameof(YieldPatches.CmdWaitPrefix),
                            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                        if (prefix != null)
                        {
                            harmony.Patch(m, new HarmonyMethod(prefix));
                            Console.Error.WriteLine($"[INFO] Patched Cmd.Wait variant");
                        }
                    }
                }
            }
            else
            {
                Console.Error.WriteLine("[WARN] Could not find MegaCrit.Sts2.Core.Commands.Cmd type");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] Failed to patch Cmd.Wait: {ex.Message}");
        }
    }

    private static void PatchTalkCmd()
    {
        try
        {
            var harmony = new Harmony("sts2headless.talkpatch");
            var talkType = typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Commands.TalkCmd");
            var playMethod = talkType?.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Play");
            if (playMethod == null)
            {
                Console.Error.WriteLine("[WARN] Could not find TalkCmd.Play to patch");
                return;
            }
            var prefix = typeof(YieldPatches).GetMethod(nameof(YieldPatches.TalkCmdPlayPrefix),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (prefix != null)
            {
                harmony.Patch(playMethod, new HarmonyMethod(prefix));
                Console.Error.WriteLine("[INFO] Patched TalkCmd.Play() to no-op (prevents enemy-move VFX crash, issue #64)");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] Failed to patch TalkCmd.Play: {ex.Message}");
        }
    }

    /// <summary>
    /// Harmless stand-ins for the view-layer singletons, so a cosmetic call made
    /// without `?.` cannot swallow the gameplay that follows it.
    ///
    /// Only types whose *entire* reachable surface is patched get a stand-in:
    /// making `Instance` non-null un-skips every `?.` site, so a half-patched type
    /// trades a known failure for an unknown one. That rules out NCombatRoom (24
    /// distinct members over ~380 call sites, and its only observed failure is a
    /// death animation) and NModalContainer (whose one gameplay path is Trial's
    /// "abandon the run" confirm popup -- better left inert than made to work).
    /// Forcing `LocalContext.IsMe` false would cover all of it in one line, but 38
    /// of its 114 call sites are negated, so that flips behaviour meant for other
    /// players.
    /// </summary>
    private static readonly Dictionary<Type, object> _viewStubs = new();

    internal static object ViewStub(Type type)
    {
        lock (_viewStubs)
        {
            if (!_viewStubs.TryGetValue(type, out var stub))
            {
                // No constructor: the stand-in exists only to be non-null, and
                // every method that could touch its (null) fields is patched out.
                stub = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
                _viewStubs[type] = stub;
            }
            return stub;
        }
    }

    private static void PatchViewSingletons()
    {
        try
        {
            var harmony = new Harmony("sts2headless.viewstubs");
            var flags = System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.DeclaredOnly;
            var skipVoid = typeof(YieldPatches).GetMethod(nameof(YieldPatches.SkipVoidPrefix));

            // Every public void method on these types is presentation only.
            // Fail closed: a type with even one unpatchable method does NOT get a
            // stand-in. Handing out a non-null Instance un-skips every `?.` call
            // site, so a half-patched type would run real view code on an object
            // whose fields were never set -- trading a known failure for an
            // unknown one. (Unpatchable here means Harmony cannot read the body,
            // always because it references GodotSharp surface our stubs lack.)
            var fullyPatched = new HashSet<Type>();
            foreach (var type in new[] { typeof(MegaCrit.Sts2.Core.Nodes.Events.NEventLayout),
                                         typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom),
                                         typeof(MegaCrit.Sts2.Core.Nodes.Audio.NAudioManager),
                                         typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager) })
            {
                int n = 0, failed = 0;
                foreach (var method in type.GetMethods(flags))
                {
                    if (method.ReturnType != typeof(void) || method.IsAbstract) continue;
                    if (method.GetBaseDefinition() != method) continue;   // overrides of Godot hooks
                    try { harmony.Patch(method, new HarmonyMethod(skipVoid)); n++; }
                    catch (Exception ex)
                    {
                        failed++;
                        Console.Error.WriteLine($"[WARN] view stub {type.Name}.{method.Name}: {ex.Message}");
                    }
                }
                if (failed == 0) fullyPatched.Add(type);
                Console.Error.WriteLine($"[INFO] Patched {n} void method(s) on {type.Name}"
                    + (failed > 0 ? $" ({failed} unpatchable -> no stand-in for this type)" : ""));
            }

            // ...and the accessors that hand those objects out.
            void PatchGetter(Type type, string property, string prefixName)
            {
                if (property == "Instance" && !fullyPatched.Contains(type))
                {
                    Console.Error.WriteLine($"[INFO] {type.Name}.Instance left null: "
                        + "its surface is not fully patched");
                    return;
                }
                var getter = type.GetProperty(property,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Instance)?.GetGetMethod();
                var prefix = typeof(YieldPatches).GetMethod(prefixName);
                if (getter == null || prefix == null)
                {
                    Console.Error.WriteLine($"[WARN] Could not patch {type.Name}.{property}");
                    return;
                }
                harmony.Patch(getter, new HarmonyMethod(prefix));
                Console.Error.WriteLine($"[INFO] Patched {type.Name}.{property} to a headless stand-in");
            }

            PatchGetter(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom), "Instance",
                        nameof(YieldPatches.EventRoomInstancePrefix));
            PatchGetter(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom), "Layout",
                        nameof(YieldPatches.EventRoomLayoutPrefix));
            PatchGetter(typeof(MegaCrit.Sts2.Core.Nodes.Audio.NAudioManager), "Instance",
                        nameof(YieldPatches.AudioManagerInstancePrefix));
            PatchGetter(typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager), "Instance",
                        nameof(YieldPatches.DebugAudioInstancePrefix));

            // Four event options call NGame.Instance.ScreenShakeTrauma()/ScreenRumble()
            // with no null check, in the MIDDLE of their gameplay. NGame.Instance is
            // null headless, so the option threw there and the rest never ran:
            //   Punch Off "Nab"        -- the curse was added, the relic never offered,
            //                             and the option stayed on screen to be retaken;
            //   Dense Vegetation "Rest"-- healed, then never raised its fight (a free
            //                             heal, with the gold option still available);
            //   Amalgamator combine    -- (both options).
            // NGame as a whole cannot be given a stand-in: it has ~200 call sites and a
            // non-null Instance would un-skip every `?.` among them. So only these
            // bodies are rewritten to fetch a stand-in, and only the two shake methods
            // (pure presentation) are made no-ops on it.
            try
            {
                var show = typeof(MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen)
                    .GetMethod("ShowScreen", System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                harmony.Patch(show, new HarmonyMethod(typeof(YieldPatches).GetMethod(
                    nameof(YieldPatches.CrystalSphereShowPrefix))));
                Console.Error.WriteLine("[INFO] Crystal Sphere screen replaced by the sphere_click protocol");
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] Crystal Sphere: {ex.Message}"); }

            try
            {
                var ngame = typeof(MegaCrit.Sts2.Core.Nodes.NGame);
                foreach (var m in ngame.GetMethods(flags)
                             .Where(m => m.Name is "ScreenShakeTrauma" or "ScreenRumble"))
                    harmony.Patch(m, new HarmonyMethod(skipVoid));
                var rewrite = new HarmonyMethod(typeof(YieldPatches).GetMethod(
                    nameof(YieldPatches.NGameStandInTranspiler)));
                var bodies = new (Type type, string method)[]
                {
                    (typeof(MegaCrit.Sts2.Core.Models.Events.PunchOff), "Nab"),
                    (typeof(MegaCrit.Sts2.Core.Models.Events.DenseVegetation), "Rest"),
                    (typeof(MegaCrit.Sts2.Core.Models.Events.Amalgamator), "CombineStrikes"),
                    (typeof(MegaCrit.Sts2.Core.Models.Events.Amalgamator), "CombineDefends"),
                };
                foreach (var (type, method) in bodies)
                {
                    var machine = type.GetNestedTypes(System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Public)
                        .FirstOrDefault(n => n.Name.StartsWith("<" + method + ">"));
                    var moveNext = machine?.GetMethod("MoveNext",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Public);
                    if (moveNext == null)
                    {
                        Console.Error.WriteLine($"[WARN] NGame stand-in: {type.Name}.{method} not found");
                        continue;
                    }
                    harmony.Patch(moveNext, transpiler: rewrite);
                    Console.Error.WriteLine($"[INFO] {type.Name}.{method}: NGame.Instance -> stand-in");
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] NGame stand-in: {ex.Message}"); }

            // An uncached asset comes back as null (the "[WARN] Asset not cached"
            // lines), and the game dereferences it immediately in places --
            // Trial's portrait VFX does GetScene(path).Instantiate<Node2D>().
            // Handing back an empty stub resource costs nothing in headless (our
            // PackedScene.Instantiate already returns a bare node) and defuses
            // 306 GetScene call sites, not just the ones we happened to hit.
            var cacheType = typeof(MegaCrit.Sts2.Core.Assets.PreloadManager).GetProperty("Cache")
                ?.PropertyType;
            foreach (var (name, postfixName) in new[] {
                ("GetScene", nameof(YieldPatches.GetScenePostfix)),
                ("GetTexture2D", nameof(YieldPatches.GetTexture2DPostfix)),
                ("GetMaterial", nameof(YieldPatches.GetMaterialPostfix)),
                ("GetCompressedTexture2D", nameof(YieldPatches.GetCompressedTexturePostfix)) })
            {
                var method = cacheType?.GetMethod(name,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                var postfix = typeof(YieldPatches).GetMethod(postfixName);
                if (method == null || postfix == null)
                {
                    Console.Error.WriteLine($"[WARN] Could not patch AssetCache.{name}");
                    continue;
                }
                try
                {
                    harmony.Patch(method, postfix: new HarmonyMethod(postfix));
                    Console.Error.WriteLine($"[INFO] Patched AssetCache.{name} to stub a missing asset");
                }
                catch (Exception ex)
                { Console.Error.WriteLine($"[WARN] AssetCache.{name}: {ex.Message}"); }
            }

            // FoulPotion.PassesCustomUsabilityCheck ends in
            // GetFoulPotionMerchantTarget(room).Item1 != null, and that target is
            // the merchant's on-screen button -- so the potion is permanently
            // unusable headless even though its effect (gold at a shop, a fight at
            // the Fake Merchant) is null-guarded and would run fine. Hand back a
            // stand-in button when the room is one the potion accepts; the only
            // consumers are that null test and a VFX call behind its own guard.
            var foulType = typeof(CombatManager).Assembly
                .GetType("MegaCrit.Sts2.Core.Models.Potions.FoulPotion");
            var targetMethod = foulType?.GetMethod("GetFoulPotionMerchantTarget",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var targetPostfix = typeof(YieldPatches).GetMethod(
                nameof(YieldPatches.FoulPotionTargetPostfix));
            if (targetMethod != null && targetPostfix != null)
            {
                try
                {
                    harmony.Patch(targetMethod, postfix: new HarmonyMethod(targetPostfix));
                    Console.Error.WriteLine("[INFO] Patched FoulPotion merchant target for headless");
                }
                catch (Exception ex)
                { Console.Error.WriteLine($"[WARN] FoulPotion target: {ex.Message}"); }
            }

            // Play hands back an int handle, and the only things done with it are
            // Stop/StopAll, which are void and patched above.
            var play = typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager)
                .GetMethods(flags).FirstOrDefault(m => m.Name == "Play");
            var playPrefix = typeof(YieldPatches).GetMethod(nameof(YieldPatches.DebugAudioPlayPrefix));
            if (play != null && playPrefix != null)
            {
                try
                {
                    harmony.Patch(play, new HarmonyMethod(playPrefix));
                    Console.Error.WriteLine("[INFO] Patched NDebugAudioManager.Play to return no handle");
                }
                catch (Exception ex)
                { Console.Error.WriteLine($"[WARN] NDebugAudioManager.Play: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] Failed to patch view singletons: {ex.Message}");
        }
    }

    private static void PatchTaskYield()
    {
        try
        {
            var harmony = new Harmony("sts2headless.yieldpatch");

            // Patch YieldAwaitable.YieldAwaiter.IsCompleted to return true
            // This makes `await Task.Yield()` execute synchronously (continuation runs inline)
            var yieldAwaiterType = typeof(System.Runtime.CompilerServices.YieldAwaitable)
                .GetNestedType("YieldAwaiter");
            if (yieldAwaiterType != null)
            {
                var isCompletedProp = yieldAwaiterType.GetProperty("IsCompleted");
                if (isCompletedProp != null)
                {
                    var getter = isCompletedProp.GetGetMethod();
                    var prefix = typeof(YieldPatches).GetMethod(nameof(YieldPatches.IsCompletedPrefix),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (getter != null && prefix != null)
                    {
                        harmony.Patch(getter, new HarmonyMethod(prefix));
                        Console.Error.WriteLine("[INFO] Patched Task.Yield() to be synchronous");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] Failed to patch Task.Yield: {ex.Message}");
        }
    }

    /// <summary>
    /// Card selector for headless mode — picks first available card for any selection prompt.
    /// Used by cards like Headbutt, Armaments, etc. that need player to choose a card.
    /// </summary>
    /// <summary>
    /// Card selector that creates a pending selection decision point.
    /// When the game needs the player to choose cards (upgrade, remove, transform, bundle pick),
    /// this stores the options and waits for the main loop to provide the answer.
    /// </summary>
    internal class HeadlessCardSelector : MegaCrit.Sts2.Core.TestSupport.ICardSelector
    {
        // Pending card selection — set by game engine, read by main loop
        public List<CardModel>? PendingOptions { get; private set; }
        public int PendingMinSelect { get; private set; }
        public int PendingMaxSelect { get; private set; }
        public string PendingPrompt { get; private set; } = "";
        private TaskCompletionSource<IEnumerable<CardModel>>? _pendingTcs;
        private volatile bool _abandoned;   // true while a discarded run is unwinding

        public bool HasPending => _pendingTcs != null && !_pendingTcs.Task.IsCompleted;

        public Task<IEnumerable<CardModel>> GetSelectedCards(
            IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            if (_abandoned)
                return Task.FromCanceled<IEnumerable<CardModel>>(new CancellationToken(true));

            var optList = options.ToList();
            if (optList.Count == 0)
                return Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());

            // If only one option and minSelect requires it, auto-select
            if (optList.Count == 1 && minSelect >= 1)
                return Task.FromResult<IEnumerable<CardModel>>(optList);

            // Store pending selection and wait
            PendingOptions = optList;
            PendingMinSelect = minSelect;
            PendingMaxSelect = maxSelect;
            _pendingTcs = new TaskCompletionSource<IEnumerable<CardModel>>();

            Console.Error.WriteLine($"[SIM] Card selection pending: {optList.Count} options, select {minSelect}-{maxSelect}");

            // Return the task — the main loop will complete it
            return _pendingTcs.Task;
        }

        public void ResolvePending(IEnumerable<CardModel> selected)
        {
            // Clear before completing. TrySetResult runs the game's continuation
            // inline, and that continuation can open the next prompt straight away
            // (a doubled Skill: Burst + Brand, Echo Form + Headbutt; Knowledge Demon's
            // chained debuffs). Clearing afterwards wiped that new prompt, leaving
            // the card's action awaiting a selection nobody could see: the queue
            // wedged and end_turn waited on the action forever.
            var tcs = _pendingTcs;
            PendingOptions = null;
            _pendingTcs = null;
            tcs?.TrySetResult(selected);
        }

        public void ResolvePendingByIndices(int[] indices)
        {
            if (PendingOptions == null) return;
            var selected = indices
                .Where(i => i >= 0 && i < PendingOptions.Count)
                .Select(i => PendingOptions[i])
                .ToList();
            ResolvePending(selected);
        }

        public void CancelPending()
        {
            // Same ordering as ResolvePending: a skipped prompt can chain the next one.
            var tcs = _pendingTcs;
            PendingOptions = null;
            _pendingTcs = null;
            tcs?.TrySetResult(Array.Empty<CardModel>());
        }

        // Pending card reward from events (GetSelectedCardReward blocks until resolved)
        public List<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult>? PendingRewardCards { get; private set; }
        private ManualResetEventSlim? _rewardWait;
        private int _rewardChoice = -1;
        // What the reward screen offers besides the cards: Skip, Reroll
        // (Driftwood), Sacrifice (Pael's Wing)... Only Skip used to be reachable.
        public IReadOnlyList<CardRewardAlternative>? PendingRewardAlternatives { get; private set; }
        private CardRewardAlternative? _rewardAlternative;
        private bool _justRerolled;

        // NOTE: STS2 build 23372702 changed ICardSelector.GetSelectedCardReward to return
        // a CardRewardSelection struct { CardModel card; CardRewardAlternative alternative }.
        // CardReward.OnSelect interprets: alternative != null → pick that alternative
        // (Skip/Reroll); else card != null → take that card; both null → skip (no card kept).
        public MegaCrit.Sts2.Core.TestSupport.CardRewardSelection GetSelectedCardReward(
            IReadOnlyList<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives)
        {
            if (options.Count == 0) return default;  // Skip
            if (_abandoned) throw new OperationCanceledException("run abandoned");

            // Store pending and block until main loop resolves
            PendingRewardCards = options.ToList();
            // The game hands the same alternatives back after a reroll and
            // leaves it to the screen to grey the button out; without that a
            // reward could be rerolled for ever.
            PendingRewardAlternatives = _justRerolled
                ? alternatives.Where(a => a.OptionId != "REROLL").ToList()
                : alternatives;
            _rewardAlternative = null;
            _rewardChoice = -1;
            _rewardWait = new ManualResetEventSlim(false);

            Console.Error.WriteLine($"[SIM] Card reward pending: {options.Count} cards (blocking)");
            _rewardWait.Wait(TimeSpan.FromSeconds(300)); // Wait up to 5 min

            var choice = _rewardChoice;
            var alternative = _rewardAlternative;
            PendingRewardCards = null;
            PendingRewardAlternatives = null;
            _rewardAlternative = null;
            _rewardWait = null;
            // Released by Reset(), not by a real choice: unwind rather than
            // returning a skip, which would carry on in the discarded run.
            if (_abandoned) throw new OperationCanceledException("run abandoned");

            _justRerolled = alternative != null && alternative.OptionId == "REROLL";
            if (alternative != null)
                return new MegaCrit.Sts2.Core.TestSupport.CardRewardSelection { alternative = alternative };
            if (choice >= 0 && choice < options.Count)
                return new MegaCrit.Sts2.Core.TestSupport.CardRewardSelection { card = options[choice].Card };
            return default;  // Skip (card=null, alternative=null)
        }

        /// <summary>
        /// Abandon any pending prompt so this selector can serve a fresh run.
        /// A leftover TCS would make the next run look like it opened a card
        /// selection the moment it started.
        /// </summary>
        public void Reset()
        {
            // Abandon, don't resolve. Completing the TCS with an empty selection
            // *resumes* the discarded run's task, which then runs the old run's
            // logic against the new one; cancelling makes the await throw so the
            // task unwinds instead. Stays abandoned until ClearAbandoned(), so a
            // prompt opened while unwinding is cancelled rather than parked.
            _abandoned = true;
            var tcs = _pendingTcs;
            _pendingTcs = null;
            PendingOptions = null;
            PendingMinSelect = 0;
            PendingMaxSelect = 0;
            PendingPrompt = "";
            tcs?.TrySetCanceled();
            var wait = _rewardWait;
            _rewardWait = null;
            _rewardChoice = -1;
            PendingRewardCards = null;
            if (wait != null) { try { wait.Set(); } catch { } }
        }

        /// <summary>Re-arm the selector once teardown is done and a fresh run is starting.</summary>
        public void ClearAbandoned() => _abandoned = false;

        public bool HasPendingReward => PendingRewardCards != null && _rewardWait != null;

        public void ResolveReward(int index)
        {
            _rewardChoice = index;
            _rewardWait?.Set();
        }

        public bool ResolveRewardAlternative(string optionId)
        {
            var alt = PendingRewardAlternatives?.FirstOrDefault(a =>
                string.Equals(a.OptionId, optionId, StringComparison.OrdinalIgnoreCase));
            if (alt == null) return false;
            _rewardAlternative = alt;
            _rewardWait?.Set();
            return true;
        }

        public void SkipReward()
        {
            _rewardChoice = -1;
            _rewardWait?.Set();
        }
    }

    internal static class YieldPatches
    {
        // Only suppress Task.Yield() when this flag is set (during end_turn processing)
        public static volatile bool SuppressYield;

        public static bool IsCompletedPrefix(ref bool __result)
        {
            if (SuppressYield)
            {
                __result = true;
                return false;
            }
            return true; // Let normal Yield behavior run
        }

        /// <summary>Harmony prefix: make Cmd.Wait() return completed task immediately (no-op in headless).</summary>
        public static bool CmdWaitPrefix(ref Task __result)
        {
            __result = Task.CompletedTask;
            return false; // Skip original method
        }

        /// <summary>
        /// Harmony prefix: no-op TalkCmd.Play (issue #64). The speech-bubble VFX
        /// (NSpeechBubbleVfx.Create + GetVfxContainer().AddChildSafely) NREs in headless,
        /// which derails enemy moves like BygoneEffigy.WakeMove mid enemy turn and forces
        /// the EndTurn nuclear fallback / false game_over. The bubble is purely cosmetic and
        /// its return value is ignored by callers, so returning null is safe.
        /// </summary>
        public static bool TalkCmdPlayPrefix(ref MegaCrit.Sts2.Core.Nodes.Vfx.NSpeechBubbleVfx? __result)
        {
            __result = null;
            return false; // Skip original method
        }

        /// <summary>Harmony prefix: skip a presentation-only void method.</summary>
        public static bool SkipVoidPrefix() => false;

        public static bool EventRoomInstancePrefix(
            ref MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom? __result)
        {
            __result = (MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom)
                RunSimulator.ViewStub(typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom));
            return false;
        }

        /// <summary>
        /// The real getter is `_eventContainer.CurrentScene as NEventLayout`, which
        /// NREs on a stand-in whose fields were never set, so it needs its own
        /// stand-in rather than inheriting one.
        /// </summary>
        public static bool EventRoomLayoutPrefix(
            ref MegaCrit.Sts2.Core.Nodes.Events.NEventLayout? __result)
        {
            __result = (MegaCrit.Sts2.Core.Nodes.Events.NEventLayout)
                RunSimulator.ViewStub(typeof(MegaCrit.Sts2.Core.Nodes.Events.NEventLayout));
            return false;
        }

        public static bool AudioManagerInstancePrefix(
            ref MegaCrit.Sts2.Core.Nodes.Audio.NAudioManager? __result)
        {
            __result = (MegaCrit.Sts2.Core.Nodes.Audio.NAudioManager)
                RunSimulator.ViewStub(typeof(MegaCrit.Sts2.Core.Nodes.Audio.NAudioManager));
            return false;
        }

        /// <summary>No screen to show: keep the minigame so the client can play it.</summary>
        public static bool CrystalSphereShowPrefix(
            MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame grid,
            ref MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereScreen? __result)
        {
            RunSimulator.SphereOpened(grid);
            __result = null;
            return false;
        }

        public static MegaCrit.Sts2.Core.Nodes.NGame NGameStandIn() =>
            (MegaCrit.Sts2.Core.Nodes.NGame)RunSimulator.ViewStub(typeof(MegaCrit.Sts2.Core.Nodes.NGame));

        /// <summary>Swap `NGame.Instance` for a non-null stand-in inside one method body.</summary>
        public static IEnumerable<CodeInstruction> NGameStandInTranspiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var getter = typeof(MegaCrit.Sts2.Core.Nodes.NGame).GetProperty("Instance")!.GetGetMethod()!;
            var standIn = typeof(YieldPatches).GetMethod(nameof(NGameStandIn))!;
            foreach (var ins in instructions)
            {
                if (ins.Calls(getter)) ins.operand = standIn;
                yield return ins;
            }
        }

        public static bool DebugAudioInstancePrefix(
            ref MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager? __result)
        {
            __result = (MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager)
                RunSimulator.ViewStub(typeof(MegaCrit.Sts2.Core.Audio.Debug.NDebugAudioManager));
            return false;
        }

        public static bool DebugAudioPlayPrefix(ref int __result)
        {
            __result = 0;
            return false;
        }

        // Postfixes, not prefixes: the cache may genuinely hold the asset, and
        // only a null result needs standing in for.
        public static void FoulPotionTargetPostfix(
            MegaCrit.Sts2.Core.Rooms.AbstractRoom room,
            ref ValueTuple<MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantButton?,
                           Godot.Control?> __result)
        {
            if (__result.Item1 != null) return;          // a real target exists
            bool shoppable = room is MegaCrit.Sts2.Core.Rooms.MerchantRoom
                || (room is MegaCrit.Sts2.Core.Rooms.EventRoom ev
                    && ev.CanonicalEvent is MegaCrit.Sts2.Core.Models.Events.FakeMerchant);
            if (!shoppable) return;
            __result = new ValueTuple<MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantButton?,
                                      Godot.Control?>(
                (MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantButton)RunSimulator.ViewStub(
                    typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantButton)), null);
        }

        public static void GetScenePostfix(ref Godot.PackedScene? __result) =>
            __result ??= new Godot.PackedScene();

        public static void GetTexture2DPostfix(ref Godot.Texture2D? __result) =>
            __result ??= new Godot.Texture2D();

        public static void GetMaterialPostfix(ref Godot.Material? __result) =>
            __result ??= new Godot.Material();

        public static void GetCompressedTexturePostfix(ref Godot.CompressedTexture2D? __result) =>
            __result ??= new Godot.CompressedTexture2D();
    }

    private static void InitLocManager()
    {
        // Create a LocManager instance with stub tables via reflection.
        // LocManager.Initialize() fails because PlatformUtil isn't available,
        // and Harmony can't patch some LocString methods due to JIT issues.
        // Solution: create an uninitialized LocManager, set its _tables, and
        // use Harmony only for the simple LocTable.GetRawText fallback.
        try
        {
            // Create uninitialized LocManager and set Instance
            var instanceProp = typeof(LocManager).GetProperty("Instance",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LocManager));
            instanceProp!.SetValue(null, instance);

            // Load REAL localization data from localization_eng/ JSON files
            var tablesField = typeof(LocManager).GetField("_tables",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var tables = new Dictionary<string, LocTable>();

            var locDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "localization_eng");
            if (Directory.Exists(locDir))
            {
                foreach (var file in Directory.GetFiles(locDir, "*.json"))
                {
                    try
                    {
                        var name = Path.GetFileNameWithoutExtension(file);
                        var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                            File.ReadAllText(file));
                        if (data != null)
                            tables[name] = new LocTable(name, data);
                    }
                    catch { }
                }
                Console.Error.WriteLine($"[INFO] Loaded {tables.Count} localization tables from {locDir}");
            }
            else
            {
                Console.Error.WriteLine($"[WARN] Localization dir not found: {locDir}");
                // Fallback: empty tables
                var tableNames = new[] {
                    "achievements","acts","afflictions","ancients","ascension",
                    "bestiary","card_keywords","card_library","card_reward_ui",
                    "card_selection","cards","characters","combat_messages",
                    "credits","enchantments","encounters","epochs","eras",
                    "events","ftues","game_over_screen","gameplay_ui",
                    "inspect_relic_screen","intents","main_menu_ui","map",
                    "merchant_room","modifiers","monsters","orbs","potion_lab",
                    "potions","powers","relic_collection","relics","rest_site_ui",
                    "run_history","settings_ui","static_hover_tips","stats_screen",
                    "timeline","vfx"
                };
                foreach (var name in tableNames)
                    tables[name] = new LocTable(name, new Dictionary<string, string>());
            }
            tablesField!.SetValue(instance, tables);

            // Set Language
            var langProp = typeof(LocManager).GetProperty("Language",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            try { langProp?.SetValue(instance, "eng"); } catch { }

            // Set CultureInfo
            var cultureProp = typeof(LocManager).GetProperty("CultureInfo",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            try { cultureProp?.SetValue(instance, System.Globalization.CultureInfo.InvariantCulture); } catch { }

            // Initialize _smartFormatter — the game uses `new SmartFormatter()`
            try
            {
                var sfField = typeof(LocManager).GetField("_smartFormatter",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                // Dump ALL fields (instance + static)
                foreach (var f in typeof(LocManager).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
                    Console.Error.WriteLine($"[DEBUG] LocManager {(f.IsStatic?"static":"inst")} field: {f.Name} ({f.FieldType.Name})");
                Console.Error.WriteLine($"[DEBUG] sfField: {sfField?.Name ?? "null"} type: {sfField?.FieldType?.Name ?? "null"}");
                if (sfField != null)
                {
                    try
                    {
                        // List constructors to find the right one
                        var ctors = sfField.FieldType.GetConstructors(
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                        Console.Error.WriteLine($"[DEBUG] SmartFormatter has {ctors.Length} constructors:");
                        foreach (var ctor in ctors)
                        {
                            var ps = ctor.GetParameters();
                            Console.Error.WriteLine($"  ({string.Join(", ", ps.Select(p => $"{p.ParameterType.Name} {p.Name}"))})");
                        }
                        // Try the one with fewest params
                        var bestCtor = ctors.OrderBy(c => c.GetParameters().Length).First();
                        var args2 = bestCtor.GetParameters().Select(p =>
                            p.HasDefaultValue ? p.DefaultValue :
                            p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null
                        ).ToArray();
                        var sf = bestCtor.Invoke(args2);
                        // Register extensions using the game's own LoadLocFormatters logic
                        // Call it via reflection on LocManager instance
                        try
                        {
                            var loadMethod = typeof(LocManager).GetMethod("LoadLocFormatters",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            if (loadMethod != null)
                            {
                                loadMethod.Invoke(instance, null);
                                Console.Error.WriteLine("[INFO] SmartFormatter initialized via LoadLocFormatters");
                            }
                            else
                            {
                                sfField.SetValue(null, sf);
                                Console.Error.WriteLine("[INFO] SmartFormatter set (no LoadLocFormatters found)");
                            }
                        }
                        catch (Exception lfEx)
                        {
                            sfField.SetValue(null, sf);
                            Console.Error.WriteLine($"[WARN] LoadLocFormatters failed: {lfEx.InnerException?.Message ?? lfEx.Message}");
                        }
                    }
                    catch (Exception sfEx)
                    {
                        Console.Error.WriteLine($"[WARN] SmartFormatter create failed: {sfEx.GetType().Name}: {sfEx.Message}");
                        if (sfEx.InnerException != null)
                            Console.Error.WriteLine($"  Inner: {sfEx.InnerException.GetType().Name}: {sfEx.InnerException.Message}");
                    }
                }
                else
                {
                    Console.Error.WriteLine("[WARN] _smartFormatter field not found in LocManager");
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] _smartFormatter init: {ex.GetType().Name}: {ex.Message}\n{ex.InnerException?.Message}"); }

            // Initialize _engTables to point to _tables (avoid null ref in fallback)
            try
            {
                var engTablesField = typeof(LocManager).GetField("_engTables",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                engTablesField?.SetValue(instance, tables);
            }
            catch { }

            Console.Error.WriteLine("[INFO] LocManager initialized with stub tables");

            // Use Harmony to patch methods that need fallback behavior
            var harmony = new Harmony("sts2headless.locpatch");

            // With real loc data loaded, we only need fallback patches for:
            // 1. LocTable.GetRawText — return key for missing entries instead of throwing
            // 2. LocManager.SmartFormat — _smartFormatter is null, return raw text instead
            // We do NOT patch GetFormattedText/GetRawText on LocString anymore
            // so the real localization pipeline works (needed for Neow event etc.)

            var getRawText = typeof(LocTable).GetMethod("GetRawText",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public,
                null, new[] { typeof(string) }, null);
            var prefix = typeof(LocPatches).GetMethod(nameof(LocPatches.GetRawTextPrefix),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (getRawText != null && prefix != null)
            {
                harmony.Patch(getRawText, new HarmonyMethod(prefix));
                Console.Error.WriteLine("[INFO] Patched LocTable.GetRawText");
            }

            // Patch GetLocString to not throw
            var getLocString = typeof(LocTable).GetMethod("GetLocString");
            var glsPrefix = typeof(LocPatches).GetMethod(nameof(LocPatches.GetLocStringPrefix),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (getLocString != null && glsPrefix != null)
            {
                try { harmony.Patch(getLocString, new HarmonyMethod(glsPrefix)); }
                catch (Exception ex4) { Console.Error.WriteLine($"[WARN] Failed to patch GetLocString: {ex4.Message}"); }
            }

            // Patch FromChooseABundleScreen to use our card selector
            try
            {
                var bundleMethod = typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd).GetMethod("FromChooseABundleScreen",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                var bundlePrefix = typeof(LocPatches).GetMethod(nameof(LocPatches.BundleScreenPrefix),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                if (bundleMethod != null && bundlePrefix != null)
                {
                    harmony.Patch(bundleMethod, new HarmonyMethod(bundlePrefix));
                    Console.Error.WriteLine("[INFO] Patched FromChooseABundleScreen");
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] Bundle patch: {ex.Message}"); }

            // Patch Neutralize.OnPlay to avoid NullRef in DamageCmd.Attack().Execute()
            try
            {
                var neutralizeType = typeof(MegaCrit.Sts2.Core.Models.Cards.Neutralize);
                var neutralizeOnPlay = neutralizeType.GetMethod("OnPlay",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (neutralizeOnPlay != null)
                {
                    var neutPrefix = typeof(LocPatches).GetMethod(nameof(LocPatches.NeutralizePrefix),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    if (neutPrefix != null)
                    {
                        harmony.Patch(neutralizeOnPlay, new HarmonyMethod(neutPrefix));
                        Console.Error.WriteLine("[INFO] Patched Neutralize.OnPlay");
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] Neutralize patch: {ex.Message}"); }

            // Patch HasEntry to always return true
            PatchMethod(harmony, typeof(LocTable), "HasEntry", nameof(LocPatches.HasEntryPrefix));

            // Patch IsLocalKey to always return true
            PatchMethod(harmony, typeof(LocTable), "IsLocalKey", nameof(LocPatches.HasEntryPrefix));

            // Patch LocString.Exists (static) to always return true
            var locStringExists = typeof(LocString).GetMethod("Exists",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (locStringExists != null)
            {
                PatchMethod(harmony, locStringExists, nameof(LocPatches.HasEntryPrefix));
            }

            // Patch LocTable.GetLocStringsWithPrefix to return empty list
            PatchMethod(harmony, typeof(LocTable), "GetLocStringsWithPrefix", nameof(LocPatches.GetLocStringsWithPrefixPrefix));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] InitLocManager failed: {ex.Message}");
        }
    }

    private static void PatchMethod(Harmony harmony, Type type, string methodName, string patchName)
    {
        try
        {
            var method = type.GetMethod(methodName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            PatchMethod(harmony, method, patchName);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] Failed to patch {type.Name}.{methodName}: {ex.Message}"); }
    }

    private static void PatchMethod(Harmony harmony, System.Reflection.MethodInfo? method, string patchName)
    {
        if (method == null) return;
        try
        {
            var prefix = typeof(LocPatches).GetMethod(patchName, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            if (prefix != null) harmony.Patch(method, new HarmonyMethod(prefix));
        }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] Failed to patch {method.Name}: {ex.Message}"); }
    }

    internal static class LocPatches
    {
        public static bool GetRawTextPrefix(LocTable __instance, string key, ref string __result)
        {
            // Return key as fallback "translation"
            __result = key;
            return false;
        }

        public static bool GetFormattedTextPrefix(LocString __instance, ref string __result)
        {
            __result = __instance?.LocEntryKey ?? "";
            return false;
        }

        public static bool GetRawTextInstancePrefix(LocString __instance, ref string __result)
        {
            __result = __instance?.LocEntryKey ?? "";
            return false;
        }


        /// <summary>Harmony prefix: replace Neutralize.OnPlay with safe damage+weak.</summary>
        public static bool NeutralizePrefix(CardModel __instance, ref Task __result,
            PlayerChoiceContext choiceContext, CardPlay cardPlay)
        {
            if (cardPlay.Target == null) { __result = Task.CompletedTask; return false; }
            __result = NeutralizeSafe(__instance, choiceContext, cardPlay);
            return false;
        }

        private static async Task NeutralizeSafe(CardModel card, PlayerChoiceContext ctx, CardPlay play)
        {
            try
            {
                await CreatureCmd.Damage(ctx, play.Target!, card.DynamicVars.Damage, card, play);
                await PowerCmd.Apply<WeakPower>(ctx, play.Target!, card.DynamicVars["WeakPower"].BaseValue,
                    card.Owner.Creature, card, false);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[WARN] Neutralize safe: {ex.Message}"); }
        }

        public static bool HasEntryPrefix(ref bool __result)
        {
            __result = true;
            return false;
        }

        public static bool GetLocStringPrefix(LocTable __instance, string key, ref LocString __result)
        {
            var nameField = typeof(LocTable).GetField("_name",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var tableName = nameField?.GetValue(__instance) as string ?? "_unknown";
            __result = new LocString(tableName, key);
            return false;
        }

        /// <summary>
        /// Intercept bundle selection — store bundles and wait for player to pick a pack index.
        /// </summary>
        public static bool BundleScreenPrefix(
            MegaCrit.Sts2.Core.Entities.Players.Player player,
            IReadOnlyList<IReadOnlyList<CardModel>> bundles,
            ref Task<IEnumerable<CardModel>> __result)
        {
            if (bundles.Count == 0)
            {
                __result = Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());
                return false;
            }

            // Store pending bundles for the main loop to present
            var sim = _bundleSimRef;
            if (sim != null)
            {
                sim._pendingBundles = bundles;
                sim._pendingBundleTcs = new TaskCompletionSource<IEnumerable<CardModel>>();
                Console.Error.WriteLine($"[SIM] Bundle selection pending: {bundles.Count} packs");

                __result = sim._pendingBundleTcs.Task;
                return false;
            }

            __result = Task.FromResult<IEnumerable<CardModel>>(bundles[0]);
            return false;
        }

        // Static reference so Harmony patch can access the simulator instance
        internal static RunSimulator? _bundleSimRef;

        public static bool GetLocStringsWithPrefixPrefix(ref IReadOnlyList<LocString> __result)
        {
            __result = new List<LocString>();
            return false;
        }
    }

    private static void Log(string message)
    {
        Console.Error.WriteLine($"[SIM] {message}");
    }

    private static Dictionary<string, object?> Error(string message) =>
        new() { ["type"] = "error", ["message"] = message };

    private static Dictionary<string, object?> ErrorWithTrace(string context, Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return new Dictionary<string, object?>
        {
            ["type"] = "error",
            ["message"] = $"{context}: {inner.GetType().Name}: {inner.Message}",
            ["stack_trace"] = inner.StackTrace,
        };
    }

    public Dictionary<string, object?> GetFullMap()
    {
        if (_runState?.Map == null)
            return Error("No map available");

        var map = _runState.Map;
        var rows = new List<List<Dictionary<string, object?>>>();
        var currentCoord = _runState.CurrentMapCoord;
        var visited = _runState.VisitedMapCoords;

        for (int row = 0; row < map.GetRowCount(); row++)
        {
            var rowNodes = new List<Dictionary<string, object?>>();
            foreach (var point in map.GetPointsInRow(row))
            {
                if (point == null) continue;
                var children = point.Children?.Select(ch => new Dictionary<string, object?>
                {
                    ["col"] = (int)ch.coord.col,
                    ["row"] = (int)ch.coord.row,
                }).ToList();

                var isVisited = visited?.Any(v => v.col == point.coord.col && v.row == point.coord.row) ?? false;
                var isCurrent = currentCoord.HasValue &&
                    currentCoord.Value.col == point.coord.col && currentCoord.Value.row == point.coord.row;

                rowNodes.Add(new Dictionary<string, object?>
                {
                    ["col"] = (int)point.coord.col,
                    ["row"] = (int)point.coord.row,
                    ["type"] = point.PointType.ToString(),
                    ["children"] = children,
                    ["visited"] = isVisited,
                    ["current"] = isCurrent,
                });
            }
            if (rowNodes.Count > 0)
                rows.Add(rowNodes);
        }

        // Boss node
        var bossNode = new Dictionary<string, object?>
        {
            ["col"] = (int)map.BossMapPoint.coord.col,
            ["row"] = (int)map.BossMapPoint.coord.row,
            ["type"] = map.BossMapPoint.PointType.ToString(),
        };

        // Add boss name/id — use BossEncounter?.Id?.Entry
        try
        {
            var bossIdEntry = _runState.Act?.BossEncounter?.Id?.Entry;
            if (!string.IsNullOrEmpty(bossIdEntry))
            {
                var monsterKey = bossIdEntry.EndsWith("_BOSS") ? bossIdEntry[..^5] : bossIdEntry;
                if (monsterKey == "THE_KIN") monsterKey = "KIN_PRIEST";
                bossNode["id"] = bossIdEntry;
                bossNode["name"] = _loc.Monster(monsterKey);
            }
        }
        catch { }

        return new Dictionary<string, object?>
        {
            ["type"] = "map",
            ["context"] = RunContext(),
            ["rows"] = rows,
            ["boss"] = bossNode,
            ["current_coord"] = currentCoord.HasValue ? new Dictionary<string, object?>
            {
                ["col"] = (int)currentCoord.Value.col,
                ["row"] = (int)currentCoord.Value.row,
            } : null,
        };
    }

    public void CleanUp()
    {
        try
        {
            if (RunManager.Instance.IsInProgress)
                RunManager.Instance.CleanUp(graceful: true);
            _runState = null;
        }
        catch (Exception ex)
        {
            Log($"CleanUp exception: {ex.Message}");
        }
    }

    #endregion
}
