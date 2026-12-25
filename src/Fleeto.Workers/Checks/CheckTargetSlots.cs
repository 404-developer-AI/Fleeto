using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Infrastructure.Data;
using Fleeto.Workers.Alerts;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Checks;

/// <summary>
/// The check states of one endpoint while a batch of its results is evaluated, with the limit on targets (<see cref="CheckTargets"/>).
/// It decides under which target a result counts, so no more states, history rows and alerts exist than the check can have.
/// </summary>
internal sealed class CheckTargetSlots
{
    private readonly FleetoDbContext _db;
    private readonly Guid _endpointId;
    private readonly Guid _clientId;
    private readonly DateTime _now;
    private readonly Dictionary<(Guid, string), CheckState> _states;
    private readonly Dictionary<(Guid, string), Alert> _openAlerts;
    private readonly Dictionary<Guid, List<CheckState>> _byCheck;
    private readonly Dictionary<(Guid, string), CheckState> _removed = [];
    private readonly List<AlertTransition> _transitions;

    public CheckTargetSlots(FleetoDbContext db, Guid endpointId, Guid clientId, DateTime now, Dictionary<(Guid, string), CheckState> states,
        Dictionary<(Guid, string), Alert> openAlerts, List<AlertTransition> transitions)
    {
        _db = db;
        _endpointId = endpointId;
        _clientId = clientId;
        _now = now;
        _states = states;
        _openAlerts = openAlerts;
        _transitions = transitions;
        _byCheck = states.Values.GroupBy(s => s.CheckDefinitionId).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>Results left out because their check has the most targets already.</summary>
    public int Refused { get; private set; }

    /// <summary>True when a target was removed to make room.</summary>
    public bool Changed { get; private set; }

    /// <summary>The target the result counts under, or null when it is left out.</summary>
    public string? TargetFor(EffectiveCheck check, IReadOnlyDictionary<string, string> parameters, CheckResult result)
    {
        var target = result.Target;
        var type = check.Definition.Type;
        if (CheckTargets.IsSecondary(type, target))
        {
            return target;
        }

        var known = _states.ContainsKey((check.Id, target));
        var own = _byCheck.GetValueOrDefault(check.Id) ?? [];
        if (CheckTargets.HasOne(type, parameters))
        {
            return OneTarget(check, parameters, result, known, [.. own.Where(s => !CheckTargets.IsSecondary(type, s.Target))]);
        }

        if (known || own.Count < CheckTargets.Maximum)
        {
            return target;
        }

        // A renewed certificate or a replaced disk has a new target: the one that has been gone longest makes room.
        var gone = own.MinBy(s => s.LastResultAt)!;
        var interval = TimeSpan.FromSeconds(3L * check.IntervalSeconds);
        if (result.Time - gone.LastResultAt < (interval > CheckTargets.GoneAfter ? interval : CheckTargets.GoneAfter))
        {
            Refused++;
            return null;
        }

        Remove(gone);
        return target;
    }

    // Nothing is left out for a check of one thing: a result under another name counts for the one state. A changed check goes on under
    // its new name, and what is left of the old one goes away with its alert.
    private string OneTarget(EffectiveCheck check, IReadOnlyDictionary<string, string> parameters, CheckResult result, bool known,
        List<CheckState> own)
    {
        var target = result.Target;
        var type = check.Definition.Type;
        if (own.Count == 0)
        {
            return target;
        }

        if (!known && own.FirstOrDefault(s => CheckTargets.IsNamed(type, parameters, s.Target)) is { } named)
        {
            return named.Target;
        }

        var current = own.MaxBy(s => s.LastResultAt)!;
        var changed = check.Definition.UpdatedAt;
        if (CheckTargets.IsNamed(type, parameters, target) || (!known && current.LastResultAt < changed && result.Time >= changed))
        {
            foreach (var other in own.Where(s => s.Target != target))
            {
                Remove(other);
            }

            return target;
        }

        return known ? target : current.Target;
    }

    /// <summary>The state of a target, made when it is not there yet.</summary>
    public (CheckState State, bool Added) StateOf(Guid checkId, string target)
    {
        var key = (checkId, target);
        if (_states.TryGetValue(key, out var state))
        {
            return (state, false);
        }

        if (_removed.Remove(key, out var before) && _db.Entry(before).State == EntityState.Deleted)
        {
            // Removed earlier in this batch and back again: the same row, started over.
            state = before;
            _db.Entry(state).State = EntityState.Modified;
            (state.ConsecutiveNonOk, state.ConsecutiveOk, state.ResetAt) = (0, 0, null);
        }
        else
        {
            state = new CheckState { EndpointId = _endpointId, CheckDefinitionId = checkId, Target = target, ClientId = _clientId };
            _db.CheckStates.Add(state);
        }

        _states[key] = state;
        if (!_byCheck.TryGetValue(checkId, out var own))
        {
            _byCheck[checkId] = own = [];
        }

        own.Add(state);
        return (state, true);
    }

    private void Remove(CheckState state)
    {
        var key = (state.CheckDefinitionId, state.Target);
        _states.Remove(key);
        _byCheck[state.CheckDefinitionId].Remove(state);
        _db.CheckStates.Remove(state);
        _removed[key] = state;
        Changed = true;
        if (_openAlerts.Remove(key, out var alert))
        {
            alert.State = AlertState.Resolved;
            alert.ResolvedAt = _now;
            alert.ResolvedReason = CheckEvaluationService.ResolvedReasonTargetGone;
            alert.UpdatedAt = _now;
            _transitions.Add(new AlertTransition(alert.Id, NotificationEvent.Resolved));
        }
    }
}
