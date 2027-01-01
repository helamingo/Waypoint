using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebModCatalogTests
{
    static WebModOffer Offer(string id, string name, string source, string repository, string description, string author,
        string version, long? downloads = null, bool native = false, bool installed = false, string? installedVersion = null) =>
        new(id, name, description, author, version, "feature", installedVersion, installed, true, 100, true)
        {
            Source = source,
            Repository = repository,
            Downloads = downloads,
            HasNativeClient = native,
        };

    static readonly WebModOffer[] Offers =
    [
        Offer("alpha", "Alpha Mod", WebModOffer.OfficialSource, "LocalExile/LocalExile-Mods",
            "First test helper", "Alice", "1.0.0", 50),
        Offer("beta", "Beta Mod", WebModOffer.OfficialSource, "LocalExile/LocalExile-Mods",
            "Second server feature", "Bob", "2.0.0", 10),
        Offer("alpha", "Alpha Community", WebModOffer.CommunitySource, "someone/community-repo",
            "Community copy of alpha", "Cara", "1.1.0", 999),
        Offer("backpack", "Extra Backpack", WebModOffer.CommunitySource, "zj1022/LocalExile-Community-Mods",
            "Adds a larger backpack", "zj1022", "1.2.3", 98, native: true),
        Offer("nodownloads", "No Count Mod", WebModOffer.CommunitySource, "someone/community-repo",
            "Downloads are unknown", "Dana", "1.0.0"),
    ];

    [Fact]
    public void All_mods_hides_a_community_row_whose_id_the_official_repository_lists()
    {
        var all = WebModQuery.Filter(Offers, "all", null, "name");
        Assert.Equal(4, all.Count);
        Assert.DoesNotContain(all, o => o.Source == WebModOffer.CommunitySource && o.Id == "alpha");
        Assert.Contains(all, o => o.Source == WebModOffer.OfficialSource && o.Id == "alpha");
        Assert.Contains(all, o => o.Id == "backpack");

        // The Community tab still shows the community copy, so the administrator can choose that publisher explicitly.
        var community = WebModQuery.Filter(Offers, "community", null, "name");
        Assert.Equal(3, community.Count);
        Assert.Contains(community, o => o.Source == WebModOffer.CommunitySource && o.Id == "alpha");

        var official = WebModQuery.Filter(Offers, "official", null, "name");
        Assert.Equal(["alpha", "beta"], official.Select(o => o.Id));
    }

    [Fact]
    public void Search_matches_name_id_author_description_and_lce_with_all_tokens()
    {
        Assert.Equal(["backpack"], WebModQuery.Filter(Offers, "all", "backpack", "name").Select(o => o.Id));
        Assert.Equal(["backpack"], WebModQuery.Filter(Offers, "all", "  ZJ1022   larger  ", "name").Select(o => o.Id));
        Assert.Equal(["backpack"], WebModQuery.Filter(Offers, "all", "lece", "name").Select(o => o.Id));
        Assert.Equal(["alpha", "beta"], WebModQuery.Filter(Offers, "official", "mod", "name").Select(o => o.Id));
        Assert.Equal(["beta"], WebModQuery.Filter(Offers, "all", "second bob", "name").Select(o => o.Id));
        Assert.Empty(WebModQuery.Filter(Offers, "all", "second alice", "name"));
        Assert.Empty(WebModQuery.Filter(Offers, "all", "no-such-mod", "name"));
        Assert.Equal(["alpha"], WebModQuery.Filter(Offers, "community", "community copy", "name").Select(o => o.Id));
    }

    [Fact]
    public void Sorting_orders_by_name_downloads_and_author()
    {
        Assert.Equal(["alpha", "beta", "backpack", "nodownloads"],
            WebModQuery.Filter(Offers, "all", null, "name").Select(o => o.Id));
        Assert.Equal(["backpack", "alpha", "beta", "nodownloads"],
            WebModQuery.Filter(Offers, "all", null, "downloads").Select(o => o.Id));
        Assert.Equal(["alpha", "beta", "nodownloads", "backpack"],
            WebModQuery.Filter(Offers, "all", null, "author").Select(o => o.Id));
        // Unrecognised source/sort values fall back safely.
        Assert.Equal(4, WebModQuery.Filter(Offers, "bogus", null, "bogus").Count);
    }

    [Fact]
    public void Installed_search_uses_the_same_tokens_and_keeps_original_order()
    {
        var entries = new[]
        {
            new ModEntry("deathrecap", "1.2.3", "feature", [], true, "Loaded", "3 hooks", @"C:\mods\deathrecap", "", "abc",
                Name: "Death Recap", Description: "Shows recent damage", Author: "shefskii"),
            new ModEntry("zoom", "1.0.0", "feature", [], false, "Disabled", "", @"C:\mods\zoom", "", "def",
                Name: "Zoom", Description: "Camera distance", Author: "someone"),
        };
        Assert.Equal(["deathrecap"], WebModQuery.FilterInstalled(entries, "damage shefskii").Select(e => e.Id));
        Assert.Equal(["zoom"], WebModQuery.FilterInstalled(entries, "zoom").Select(e => e.Id));
        Assert.Empty(WebModQuery.FilterInstalled(entries, "absent"));
        Assert.Same(entries, WebModQuery.FilterInstalled(entries, "  "));
    }

    [Fact]
    public void Enabled_dependents_finds_disabled_and_transitive_mods()
    {
        var installed = new[]
        {
            new ModEntry("base", "1.0.0", "feature", [], true, "Loaded", "", @"C:\mods\base", "", "a"),
            new ModEntry("mid", "1.0.0", "feature", ["base"], true, "Loaded", "", @"C:\mods\mid", "", "b"),
            new ModEntry("leaf", "1.0.0", "feature", ["mid"], true, "Loaded", "", @"C:\mods\leaf", "", "c"),
            new ModEntry("off", "1.0.0", "feature", ["base"], false, "Disabled", "", @"C:\mods\off", "", "d"),
        };
        Assert.Equal(["leaf", "mid"], WebModQuery.EnabledDependents(installed, "base").Select(e => e.Id));
        Assert.Empty(WebModQuery.EnabledDependents(installed, "leaf"));
    }

    [Fact]
    public void Dependency_state_allows_required_updates_and_blocks_unavailable_or_unbuilt_dependencies()
    {
        var missing = new WebModDependency("base", "Base", "1.0.0", "", false, false, true, false, false);
        Assert.True(missing.NeedsAction);
        Assert.False(missing.Blocked);
        var disabled = missing with { Installed = true, InstalledVersion = "1.0.0", UpdateAvailable = false };
        Assert.True(disabled.NeedsAction);
        var update = missing with { Installed = true, InstalledVersion = "0.9.0", UpdateAvailable = true };
        Assert.False(update.Blocked);
        Assert.True(update.NeedsAction);
        Assert.False(update.Satisfied);
        var unbuilt = disabled with { Built = false };
        Assert.True(unbuilt.Blocked);
        var outdated = disabled with { InstalledVersion = "0.9.0", UpdateAvailable = false };
        Assert.True(outdated.Blocked);
        var unavailable = missing with { Unavailable = true };
        Assert.True(unavailable.Blocked);
        var satisfied = disabled with { Enabled = true };
        Assert.True(satisfied.Satisfied);
        Assert.False(satisfied.NeedsAction);
    }

    [Fact]
    public void Installed_offer_reports_update_only_when_catalog_version_is_newer()
    {
        var current = new WebModOffer("alpha", "Alpha Mod", "d", "Alice", "1.2.0", "feature", "1.2.0", true, true, 100, true)
        {
            UpdateAvailable = true,
        };
        Assert.True(current.CanUpdate);
        Assert.False((current with { Installed = false }).CanUpdate);
        Assert.False((current with { UpdateAvailable = false }).CanUpdate);
    }

    [Fact]
    public void Compatibility_view_reports_checking_clean_warning_and_error_states()
    {
        var warning = new ModCheckFinding("alpha", ModCheckSeverity.Warning, ModCheckCategory.Dependency, "DEP", "Version mismatch");
        var error = new ModCheckFinding("beta", ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "ABI", "Missing method");
        var report = new ModLoadoutCheckReport("key", DateTime.UtcNow, [warning, error], false, false);
        var view = WebModCompatibility.View(report, false, true);
        Assert.Equal(L.Text("Compatibility issues found"), view.Headline);
        Assert.Equal(L.Text("Errors: {0}, Warnings: {1}", 1, 1), view.Badge);
        Assert.Equal(WebCompatTone.Bad, view.Tone);
        Assert.True(view.CanExpand);
        Assert.Contains("Missing method", view.Details);
        Assert.Equal(L.Text("Errors: {0}", 1), WebModCompatibility.FindingBadge([error]));
        Assert.Equal(L.Text("Warnings: {0}", 1), WebModCompatibility.FindingBadge([warning]));
        Assert.Equal(L.Text("{0} (+{1} more)", "Missing method", 1), WebModCompatibility.SummaryLine([warning, error]));

        var clean = report with { Findings = [] };
        var cleanView = WebModCompatibility.View(clean, false, true);
        Assert.Equal(L.Text("All enabled mods compatible"), cleanView.Headline);
        Assert.Equal(WebCompatTone.Good, cleanView.Tone);
        Assert.Equal(L.Text("No enabled mods to check"), WebModCompatibility.View(clean, false, false).Headline);
        Assert.Equal(L.Text("Checking mod compatibility…"), WebModCompatibility.View(null, true, true).Headline);
        Assert.Equal(L.Text("Mod compatibility not checked yet."), WebModCompatibility.View(null, false, true).Headline);
    }

    [Fact]
    public void Relationship_helpers_describe_required_recommended_and_dependent_states()
    {
        var missing = new ResolvedModDependency("base", "Base", "Needed", ModRelationStatus.Available, false, true)
        {
            RequiredVersion = ">=1.0.0",
        };
        Assert.Equal(L.Text("Missing"), WebModCompatibility.RequiredStatus(missing));
        Assert.Contains(">=1.0.0", WebModCompatibility.DependencyNote(missing));
        var disabled = new ResolvedModDependency("base", "Base", "", ModRelationStatus.Installed, false, true);
        Assert.Equal(L.Text("Installed (disabled)"), WebModCompatibility.RequiredStatus(disabled));
        Assert.Equal(L.Text("Installed (disabled)"), WebModCompatibility.RecommendedStatus(disabled));
        Assert.Equal(L.Text("Installed (disabled)"), WebModCompatibility.DependentStatus(
            new ResolvedModDependent("base", "Base", "", "", ModRelationStatus.Installed, false, true)));
        Assert.Equal(L.Text("In catalog"), WebModCompatibility.DependentStatus(
            new ResolvedModDependent("base", "Base", "", "", ModRelationStatus.Available, false, true)));
    }

    [Fact]
    public void Custom_repository_offers_are_kept_separate_and_filter_by_repository()
    {
        var offers = Offers.Concat(new[]
        {
            Offer("gamma", "Gamma Mod", WebModOffer.CustomSource, "someone/custom-repo",
                "Custom server feature", "Dana", "1.0.0"),
            Offer("alpha", "Alpha Custom", WebModOffer.CustomSource, "other/custom-repo",
                "Custom copy of alpha", "Eve", "1.1.0"),
        }).ToArray();
        var all = WebModQuery.Filter(offers, "all", null, "name");
        Assert.Contains(all, o => o.Source == WebModOffer.CustomSource && o.Id == "gamma");
        Assert.Contains(all, o => o.Source == WebModOffer.CustomSource && o.Id == "alpha");
        Assert.Contains(all, o => o.Source == WebModOffer.OfficialSource && o.Id == "alpha");

        var first = WebModQuery.Filter(offers, WebModQuery.CustomSourceValue("someone/custom-repo"), null, "name");
        Assert.Equal(["gamma"], first.Select(o => o.Id));
        Assert.Empty(WebModQuery.Filter(offers, WebModQuery.CustomSourceValue("unknown/repo"), null, "name"));
        var official = WebModQuery.Filter(offers, "official", null, "name");
        Assert.DoesNotContain(official, o => o.Id == "gamma");
    }

    [Fact]
    public void Add_and_remove_custom_repository_persists_canonical_selection()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            Assert.False(runtime.AddModRepository("not a repository").Ok);
            var added = runtime.AddModRepository("https://github.com/SomeOwner/Custom-Mods/tree/dev/", "admin");
            Assert.True(added.Ok, added.Message);
            var source = Assert.Single(runtime.CustomModRepositories);
            Assert.Equal("SomeOwner/Custom-Mods", source.Key);
            Assert.Equal("SomeOwner/Custom-Mods/tree/dev", source.Selection);
            Assert.False(runtime.AddModRepository("github.com/SomeOwner/Custom-Mods/tree/dev", "admin").Ok);
            Assert.False(runtime.AddModRepository("https://github.com/LocalExile/LocalExile-Mods", "admin").Ok);
            Assert.True(runtime.RemoveModRepository(source.Selection, "admin").Ok);
            Assert.Empty(runtime.CustomModRepositories);
            Assert.False(runtime.RemoveModRepository(source.Selection, "admin").Ok);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Install_catalog_rejects_an_unknown_source_before_any_work()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            var result = await runtime.InstallCatalogModAsync("other", "example");
            Assert.NotNull(result);
            Assert.False(result.Ok);
            Assert.Contains("Unsupported mod source", result.Message);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
