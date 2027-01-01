using System.Globalization;
using Launcher.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Waypoint.Web.Pages;

public partial class Audit
{
    sealed record PendingPrune(WebAuditPrunePlan Plan, string Token);

    IReadOnlyList<AuditEntry> _entries = [];
    AuditLogStats _stats = new(0, 0);
    string _search = "";
    string _result = "";
    DateTime? _from;
    DateTime? _to;
    int _days = 90;
    bool _busy;
    string? _message;
    bool _messageOk;
    PendingPrune? _pending;

    protected override void OnInitialized() => Load();

    void Load()
    {
        try
        {
            _entries = Runtime.RecentAuditEntries(1000);
            _stats = Runtime.AuditDirectoryStats();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Fail(e.Message);
        }
    }

    async Task<string> User() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "web";

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }

    IReadOnlyList<string> ResultOptions =>
        [.. _entries.Select(e => e.Result).Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    IReadOnlyList<AuditEntry> FilteredEntries()
    {
        IEnumerable<AuditEntry> query = _entries;
        if (!string.IsNullOrWhiteSpace(_result))
            query = query.Where(e => string.Equals(e.Result, _result, StringComparison.OrdinalIgnoreCase));
        if (_from is { } fromDate) query = query.Where(e => e.At.LocalDateTime.Date >= fromDate.Date);
        if (_to is { } toDate) query = query.Where(e => e.At.LocalDateTime.Date <= toDate.Date);
        string q = _search.Trim();
        if (q.Length > 0)
        {
            bool Has(string? value) => value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
            query = query.Where(e => Has(e.User) || Has(e.RemoteIp) || Has(e.Action) || Has(e.Result) || Has(e.Detail));
        }
        return [.. query];
    }

    string StatsText => L.Text("{0} file(s), {1} KB", _stats.Files, (_stats.Bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture));

    void ClearFilters()
    {
        _search = "";
        _result = "";
        _from = null;
        _to = null;
    }

    async Task PlanPruneAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        _pending = null;
        try
        {
            var plan = Runtime.PlanAuditPrune(_days);
            if (plan.EntriesToRemove == 0)
            {
                _messageOk = true;
                _message = L.Text("No audit entries are older than {0} day(s).", _days);
            }
            else
            {
                string user = await User();
                string target = plan.Cutoff.UtcTicks.ToString(CultureInfo.InvariantCulture);
                _pending = new(plan, Confirmations.Create("audit:prune", target, user));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    void CancelPrune()
    {
        _pending = null;
        _message = null;
    }

    async Task ConfirmPruneAsync()
    {
        if (_busy || _pending is not { } pending) return;
        _busy = true;
        _message = null;
        try
        {
            string user = await User();
            string target = pending.Plan.Cutoff.UtcTicks.ToString(CultureInfo.InvariantCulture);
            if (!Confirmations.Consume(pending.Token, "audit:prune", target, user))
            {
                _pending = null;
                Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
                return;
            }
            _pending = null;
            var result = Runtime.PruneAudit(pending.Plan.Cutoff, user);
            _messageOk = result.Ok;
            _message = result.Message;
            Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    static string ResultClass(string result) => result.ToLowerInvariant() switch
    {
        "ok" => "good",
        "failed" or "locked" => "bad",
        "cancelled" or "attempt" => "warn",
        _ => "",
    };
}
