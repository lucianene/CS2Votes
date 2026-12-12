using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace CS2Votes;

// Rock the vote. When it passes, the match ends
public sealed partial class CS2Votes
{
    private readonly HashSet<ulong> _rtvVoters = [];
    private bool _rtvPassed;
    private int? _savedMaxRounds;
    // Round and time caps the map started with, read after the cfg exec.
    private bool _extended;
    private bool _limitsCaptured;
    private int _baseMaxRounds;
    private int _baseTimeLimitMinutes;
    private void ResetRtv()
    {
        _rtvVoters.Clear();
        _rtvPassed = false;
    }
    private int RtvNeeded(int humans) => Math.Max(1, (int)Math.Ceiling(humans * Config.Rtv.Percent));
    private bool MatchIsEnding => _changing || _intermissionHandled;
    private void DoRtv(CCSPlayerController player)
    {
        if (!Config.Rtv.Enabled)
        {
            Reply(player, "rtv.disabled");
            return;
        }
        if (MatchIsEnding)
        {
            Reply(player, "rtv.too_late");
            return;
        }
        if (_rtvPassed)
        {
            Reply(player, "rtv.already_passed");
            return;
        }
        if (IsWarmup)
        {
            Reply(player, "rtv.warmup");
            return;
        }

        var humans = Humans().Count;
        if (humans < Config.Rtv.MinPlayers)
        {
            // Too few people for a vote. Whoever is here changes the map now.
            _rtvPassed = true;
            Broadcast("rtv.passed_now");
            EndMatch(true);
            return;
        }

        var wait = Config.Rtv.AllowAfterSeconds - SecondsSinceMapStart;
        if (wait > 0)
        {
            Reply(player, "rtv.wait", wait);
            return;
        }

        var needed = RtvNeeded(humans);
        if (!_rtvVoters.Add(player.SteamID))
        {
            Reply(player, "rtv.already", _rtvVoters.Count, needed);
            return;
        }

        Broadcast("rtv.voted", player.PlayerName, _rtvVoters.Count, needed);
        CheckRtvThreshold();
    }

    private void DoUnRtv(CCSPlayerController player)
    {
        if (_rtvPassed || MatchIsEnding)
        {
            Reply(player, "rtv.too_late");
            return;
        }
        if (!_rtvVoters.Remove(player.SteamID))
        {
            Reply(player, "rtv.not_voted");
            return;
        }
        Broadcast("rtv.removed", player.PlayerName, _rtvVoters.Count, RtvNeeded(Humans().Count));
    }

    private void CheckRtvThreshold()
    {
        if (_rtvPassed || MatchIsEnding || _rtvVoters.Count == 0)
            return;

        // only count voters that are still here, no lefties
        var here = Humans().Select(p => p.SteamID).ToHashSet();
        _rtvVoters.IntersectWith(here);

        if (_rtvVoters.Count >= RtvNeeded(here.Count))
            RtvPass(forcedBy: null);
    }

    private void RtvPass(string? forcedBy)
    {
        _rtvPassed = true;
        var now = forcedBy != null || Config.Rtv.Mode.Equals("Now", StringComparison.OrdinalIgnoreCase);

        if (forcedBy != null)
            Broadcast("rtv.forced", forcedBy);
        else
            Broadcast(now ? "rtv.passed_now" : "rtv.passed_round");

        EndMatch(now);
    }

    private void EndMatch(bool now)
    {
        var rules = GameRules;
        if (rules == null)
        {
            Logger.LogError("No game rules entity; cannot end the match.");
            return;
        }

        // The match ends when the number of played rounds reaches mp_maxrounds.
        _savedMaxRounds ??= MaxRounds;
        var target = RoundsPlayed + 1;
        Server.ExecuteCommand($"mp_maxrounds {target}");
        Logger.LogInformation("Match end requested ({Mode}): mp_maxrounds {Old} -> {New}",
            now ? "now" : "after this round", _savedMaxRounds, target);

        if (now)
            EndMatchNow(rules);
    }

    /// <summary>
    /// ends the current round at once, so that the match ends.
    /// we let the round clock end, the engine then ends the round
    /// the normal way (mp_default_team_winner_no_objective) and the mode script accepts it.
    /// </summary>
    private void EndMatchNow(CCSGameRules rules)
    {
        var elapsed = Server.CurrentTime - rules.RoundStartTime;
        var roundTime = Math.Max(1, (int)Math.Ceiling(elapsed) + 1);
        Logger.LogInformation("Round clock set to {New} s (was {Old} s, {Elapsed:0} s played).",
            roundTime, rules.RoundTime, elapsed);
        rules.RoundTime = roundTime;
        if (_gameRulesProxy is { IsValid: true })
            Utilities.SetStateChanged(_gameRulesProxy, "CCSGameRulesProxy", "m_pGameRules");

        // if the round is still running after the clock ended
        var roundStart = rules.RoundStartTime;
        AddTimer(4.0f, () =>
        {
            var r = GameRules;
            if (r == null || _intermissionHandled || r.RoundStartTime != roundStart)
                return;
            Logger.LogWarning("The round did not end from the clock; calling TerminateRound.");
            r.TerminateRound(3f, RoundEndReason.TerroristsWin);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void RestoreMaxRounds()
    {
        if (_savedMaxRounds is not { } value)
            return;
        _savedMaxRounds = null;
        var current = ConVar.Find("mp_maxrounds")?.GetPrimitiveValue<int>();
        if (current != value)
            Server.ExecuteCommand($"mp_maxrounds {value}");
    }

    /// <summary>
    /// Put the pre-extend caps back, then forget the extend. Cancel-vote still
    /// uses <see cref="RestoreMaxRounds"/> so a cancelled RTV keeps the extension.
    /// </summary>
    private void ReleaseExtendedLimits()
    {
        if (_extended && (_baseMaxRounds > 0 || _baseTimeLimitMinutes > 0))
        {
            if (_baseMaxRounds > 0)
                Server.ExecuteCommand($"mp_maxrounds {_baseMaxRounds}");
            if (_baseTimeLimitMinutes > 0)
                Server.ExecuteCommand($"mp_timelimit {_baseTimeLimitMinutes}");
            _savedMaxRounds = null;
        }
        else
        {
            RestoreMaxRounds();
        }

        ResetExtend();
    }

    private void ResetExtend()
    {
        _extended = false;
        _limitsCaptured = false;
        _baseMaxRounds = 0;
        _baseTimeLimitMinutes = 0;
    }

    /// <summary>
    /// Remember the live caps. A later call refreshes them until !extend
    /// has doubled them, and then writes the doubled caps again so a late
    /// cfg exec cannot put the short limit back.
    /// </summary>
    private void CaptureOrReapplyLimits()
    {
        if (_extended)
        {
            ApplyExtendedLimits();
            return;
        }

        var rounds = MaxRounds;
        var minutes = TimeLimitMinutes;
        if (rounds <= 0 && minutes <= 0)
            return;
        _baseMaxRounds = rounds;
        _baseTimeLimitMinutes = minutes;
        _limitsCaptured = true;
    }

    private void DoExtend(CCSPlayerController player)
    {
        if (MatchIsEnding || _rtvPassed)
        {
            Reply(player, "extend.too_late");
            return;
        }
        if (_extended)
        {
            Reply(player, "extend.already", DoubledRounds, DoubledMinutes);
            return;
        }

        CaptureOrReapplyLimits();
        if (!_limitsCaptured)
        {
            Reply(player, "extend.not_ready");
            return;
        }

        _extended = true;
        ApplyExtendedLimits();
        Broadcast("extend.done", player.PlayerName, DoubledRounds, DoubledMinutes);
        Logger.LogInformation("{Player} extended the map: mp_maxrounds {Rounds}, mp_timelimit {Minutes}",
            player.PlayerName, DoubledRounds, DoubledMinutes);
    }

    private void ApplyExtendedLimits()
    {
        if (_baseMaxRounds > 0)
            Server.ExecuteCommand($"mp_maxrounds {DoubledRounds}");
        if (_baseTimeLimitMinutes > 0)
            Server.ExecuteCommand($"mp_timelimit {DoubledMinutes}");
    }

    private int DoubledRounds => _baseMaxRounds * 2;
    private int DoubledMinutes => _baseTimeLimitMinutes * 2;

    private int TimeLimitMinutes
    {
        get
        {
            var raw = ConVar.Find("mp_timelimit")?.StringValue;
            if (string.IsNullOrWhiteSpace(raw))
                return 0;
            if (!float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes))
                return 0;
            return (int)Math.Round(minutes);
        }
    }
}