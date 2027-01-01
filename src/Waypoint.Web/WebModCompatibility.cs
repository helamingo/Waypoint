using Launcher.Core;

namespace Waypoint.Web;

public enum WebCompatTone { Neutral, Good, Warn, Bad }

public sealed record WebModCompatibilityView(string Headline, string Badge, WebCompatTone Tone, bool CanExpand, string Details);

/// <summary>Presentation helpers for the shared loadout compatibility report and mod relationships on the Web Mods page.</summary>
public static class WebModCompatibility
{
    public static WebModCompatibilityView View(ModLoadoutCheckReport? report, bool checking, bool hasEnabledMods)
    {
        string badge = report is null ? "" : FindingBadge(report.Findings);
        bool canExpand = report is { Findings.Count: > 0 };
        string details = canExpand ? FormatDetails(report!) : "";
        if (checking)
            return new(L.Text("Checking mod compatibility…"), report is { IsClean: false } ? badge : "", WebCompatTone.Neutral, canExpand, details);
        if (report is null)
            return new(L.Text("Mod compatibility not checked yet."), "", WebCompatTone.Neutral, false, "");
        if (report.ErrorCount > 0)
            return new(L.Text("Compatibility issues found"), badge, WebCompatTone.Bad, true, details);
        if (report.WarningCount > 0)
            return new(L.Text("Compatibility warnings found"), badge, WebCompatTone.Warn, true, details);
        return new(hasEnabledMods ? L.Text("All enabled mods compatible") : L.Text("No enabled mods to check"),
            "", WebCompatTone.Good, canExpand, details);
    }

    public static string FindingBadge(IReadOnlyList<ModCheckFinding> findings)
    {
        if (findings.Count == 0) return "";
        int errors = findings.Count(f => f.Severity == ModCheckSeverity.Error);
        int warnings = findings.Count(f => f.Severity == ModCheckSeverity.Warning);
        if (errors == 0 && warnings == 0) return "";
        if (errors > 0 && warnings > 0) return L.Text("Errors: {0}, Warnings: {1}", errors, warnings);
        return errors > 0 ? L.Text("Errors: {0}", errors) : L.Text("Warnings: {0}", warnings);
    }

    public static string SummaryLine(IReadOnlyList<ModCheckFinding> findings)
    {
        var actionable = findings
            .Where(f => f.Severity is ModCheckSeverity.Error or ModCheckSeverity.Warning)
            .OrderByDescending(f => f.Severity)
            .ToArray();
        if (actionable.Length == 0) return "";
        return actionable.Length == 1
            ? actionable[0].Summary
            : L.Text("{0} (+{1} more)", actionable[0].Summary, actionable.Length - 1);
    }

    public static string Details(ModLoadoutCheckReport report) => FormatDetails(report);

    static string FormatDetails(ModLoadoutCheckReport report)
    {
        string badge = FindingBadge(report.Findings);
        string summary = badge.Length > 0 ? badge : L.Text("All compatibility checks passed.");
        return report.FormatDetails(summary);
    }

    public static string SeverityText(ModCheckSeverity severity) => severity switch
    {
        ModCheckSeverity.Error => L.Text("Error"),
        ModCheckSeverity.Warning => L.Text("Warning"),
        _ => L.Text("Info"),
    };

    public static string RequiredStatus(ResolvedModDependency dependency) => dependency.Status switch
    {
        ModRelationStatus.Installed when !dependency.IsBuilt => L.Text("Not built"),
        ModRelationStatus.Installed => dependency.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"),
        ModRelationStatus.UpdateAvailable => L.Text("Update required"),
        ModRelationStatus.VersionUnavailable => L.Text("Version unavailable"),
        ModRelationStatus.Available => L.Text("Missing"),
        _ => L.Text("Unavailable"),
    };

    public static string RecommendedStatus(ResolvedModDependency dependency) => dependency.Status switch
    {
        ModRelationStatus.Installed when !dependency.IsBuilt => L.Text("Not built"),
        ModRelationStatus.Installed => dependency.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"),
        ModRelationStatus.UpdateAvailable => L.Text("Update available"),
        ModRelationStatus.VersionUnavailable => L.Text("Version unavailable"),
        ModRelationStatus.Available => L.Text("Missing"),
        _ => L.Text("Unavailable"),
    };

    public static string DependencyNote(ResolvedModDependency dependency)
    {
        var parts = new List<string>();
        if (dependency.RequiredVersion.Length > 0)
        {
            parts.Add(dependency.Status == ModRelationStatus.VersionUnavailable && dependency.InstalledVersion.Length > 0
                ? L.Text("Requires {0}; installed {1}.", dependency.RequiredVersion, dependency.InstalledVersion)
                : L.Text("Requires {0}", dependency.RequiredVersion));
        }
        if (dependency.Reason.Length > 0) parts.Add(dependency.Reason);
        else if (!dependency.IsDirect)
            parts.Add(dependency.RequiredBy.Count > 0
                ? L.Text("Required by {0}.", string.Join(", ", dependency.RequiredBy))
                : L.Text("Required by another dependency."));
        return string.Join(" · ", parts);
    }

    public static string DependentStatus(ResolvedModDependent dependent) =>
        dependent.Status == ModRelationStatus.Installed
            ? (dependent.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"))
            : L.Text("In catalog");

    public static string DependentNote(ResolvedModDependent dependent)
    {
        var parts = new List<string>();
        if (dependent.Status != ModRelationStatus.Installed) parts.Add(L.Text("In catalog"));
        else if (!dependent.IsEnabled) parts.Add(L.Text("Disabled"));
        if (dependent.RequiredVersion.Length > 0) parts.Add(L.Text("Requires {0}", dependent.RequiredVersion));
        if (dependent.Reason.Length > 0) parts.Add(dependent.Reason);
        return string.Join(" · ", parts);
    }

    public static string RelationStatus(ResolvedModRelation relation) =>
        relation.IsActive ? L.Text("Enabled in this checkout") : L.Text("Not enabled in this checkout");
}
