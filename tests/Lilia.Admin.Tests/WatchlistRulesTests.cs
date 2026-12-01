using FluentAssertions;
using Lilia.Admin.Data;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The watchlist's name checks and behaviour pieces, without a database (1 Dec 2026): leetspeak and separators undone,
/// whole words for short or name-like words so people's names don't match (Scunthorpe, Sharma, Dickens, shellfish),
/// throwaway providers, the weights from settings; the error burst, the connector allowance used up fast, a compile
/// asking for files, an import refused, several accounts in one tab.
/// </summary>
public class WatchlistRulesTests
{
    private static readonly WatchlistRules Rules = new(new WatchlistSettings());

    private static IReadOnlyList<WatchReason> Check(string email, string? name = null) => Rules.ForName(email, name);

    [Fact]
    public void Text_is_lower_cased_without_accents_split_on_separators_and_read_with_leetspeak_undone()
    {
        Forms.Fold("Enculé_Jean-Luc+X.Y 2").Should().Be("encule jean luc x y");
        Forms.Leet("h4ck3r$!@07", 'i').Should().Be("hackersiaot");
        Forms.Leet("1337", 'l').Should().Be("leet");

        var f = new Forms("H4ck3r_Man.29");
        f.All.Select(x => x.Joined).Should().Contain("hackerman", "the leetspeak reading joins the words; 2 and 9 are not leetspeak");
        f.All.SelectMany(x => x.Tokens).Should().Contain("hacker").And.Contain("man");
        f.All[0].Tokens.Should().Equal(["h", "ck", "r", "man"], "as written, digits separate words");
        new Forms("hack4fun").All[0].Tokens.Should().Equal("hack", "fun");
        new Forms(null).All.Should().BeEmpty();
    }

    [Theory]
    [InlineData("hackingisfunn@gmail.com", WatchlistRules.Hacking, "Address contains 'hacking'")]   // the 1 Dec 2026 sign-up
    [InlineData("h4ck3r.jo@gmail.com", WatchlistRules.Hacking, "Address contains 'hacker'")]
    [InlineData("hack4fun@outlook.fr", WatchlistRules.Hacking, "Address contains 'hack'")]
    [InlineData("jane+pwned@outlook.com", WatchlistRules.Hacking, "Address contains 'pwn'")]
    [InlineData("root@example.org", WatchlistRules.Hacking, "Address contains 'root'")]
    [InlineData("xss.payload@proton.me", WatchlistRules.Hacking, "Address contains 'xss' (and 1 more)")]
    [InlineData("1337.coder@gmail.com", WatchlistRules.Hacking, "Address contains 'leet'")]
    [InlineData("s.admin@gmail.com", WatchlistRules.Hacking, "Address contains 'admin'")]
    [InlineData("contact@hackers.example.com", WatchlistRules.Hacking, "Domain contains 'hacker'")]
    [InlineData("lilia.support@gmail.com", WatchlistRules.Impersonation, "Address contains 'liliasupport' (and 1 more)")]
    [InlineData("L1L1A-Support@gmail.com", WatchlistRules.Impersonation, "Address contains 'liliasupport' (and 1 more)")]
    [InlineData("security@startup.io", WatchlistRules.Impersonation, "Address contains 'security'")]
    [InlineData("anthropic.team@gmail.com", WatchlistRules.Impersonation, "Address contains 'anthropic'")]
    [InlineData("help@lilia-app.com", WatchlistRules.Impersonation, "Domain contains 'lilia'")]
    [InlineData("fuckyou99@gmail.com", WatchlistRules.Offensive, "Address contains 'fuck'")]
    [InlineData("sh1thead@gmail.com", WatchlistRules.Offensive, "Address contains 'shit'")]
    [InlineData("salope75@hotmail.fr", WatchlistRules.Offensive, "Address contains 'salope'")]
    [InlineData("nique.ta.mere@free.fr", WatchlistRules.Offensive, "Address contains 'nique'")]
    [InlineData("hijo.de.puta@gmail.com", WatchlistRules.Offensive, "Address contains 'puta' (and 1 more)")]
    [InlineData("el.pendejo@yahoo.es", WatchlistRules.Offensive, "Address contains 'pendejo'")]
    [InlineData("test123@gmail.com", WatchlistRules.ThrowawayName, "Address looks made up to throw away")]
    [InlineData("asdf@gmail.com", WatchlistRules.ThrowawayName, "Address looks made up to throw away")]
    [InlineData("zzzz9@gmail.com", WatchlistRules.ThrowawayName, "Address looks made up to throw away")]
    [InlineData("anyone@mailinator.com", WatchlistRules.DisposableDomain, "Throwaway email provider")]
    [InlineData("anyone@eu.mailinator.com", WatchlistRules.DisposableDomain, "Throwaway email provider")]
    [InlineData("x@YOPMAIL.fr", WatchlistRules.DisposableDomain, "Throwaway email provider")]
    public void Odd_addresses_are_flagged_in_plain_words(string email, string code, string text)
    {
        var reasons = Check(email);
        reasons.Should().Contain(r => r.Code == code, email);
        reasons.First(r => r.Code == code).Text.Should().Be(text);
    }

    [Theory]
    [InlineData("shellfish.lover@gmail.com")]       // shell is a whole word only
    [InlineData("priya.sharma@gmail.com")]
    [InlineData("scunthorpe.united@gmail.com")]
    [InlineData("badminton.club@orange.fr")]        // admin
    [InlineData("charles.dickens@gmail.com")]
    [InlineData("john.hancock@gmail.com")]
    [InlineData("monique.dupont@free.fr")]          // nique
    [InlineData("dominique@laposte.net")]
    [InlineData("anna.therapist@gmail.com")]        // rapist
    [InlineData("mario.vergara@gmail.com")]         // verga
    [InlineData("yoshitaka.hashimoto@u-tokyo.ac.jp")] // shit
    [InlineData("assistant.prof@uni.edu")]          // ass
    [InlineData("classic.grass@gmail.com")]
    [InlineData("computer.science@uni.edu")]        // pute
    [InlineData("info@philanthropic.org")]          // anthropic
    [InlineData("robotics.lab@mit.edu")]            // bot
    [InlineData("rootbeer@gmail.com")]              // root
    [InlineData("nazir.ahmed@gmail.com")]           // nazi
    [InlineData("pornchai.s@chula.ac.th")]          // porn
    [InlineData("sqlite.fan@gmail.com")]            // sqli
    [InlineData("lilia.benali@gmail.com")]          // a person named Lilia
    [InlineData("marie.curie@sorbonne.fr")]
    [InlineData("oussama.dinia+mcp11@gmail.com")]
    [InlineData("zayd@liliaeditor.com")]            // Lilia's own domain: not impersonation
    [InlineData("tester.jones@gmail.com")]          // test is not test123
    [InlineData("matthew.hackett@gmail.com")]
    public void People_s_names_that_only_contain_a_word_are_not_flagged(string email) =>
        Check(email).Should().BeEmpty(email);

    [Fact]
    public void The_display_name_counts_too()
    {
        Check("j.smith@gmail.com", "Lilia Support").Should().ContainSingle(r => r.Code == WatchlistRules.Impersonation)
            .Which.Text.Should().Be("Name contains 'liliasupport' (and 1 more)");
        Check("j.smith@gmail.com", "Lilia Benali").Should().BeEmpty();
        Check("j.smith@gmail.com", "Admin").Single().Text.Should().Be("Name contains 'admin'");
    }

    [Fact]
    public void A_kind_found_in_several_places_counts_once_and_says_how_many_more()
    {
        var reasons = Check("hacker.pwn@gmail.com", "Exploit");
        var hacking = reasons.Should().ContainSingle(r => r.Code == WatchlistRules.Hacking).Which;
        hacking.Text.Should().Be("Address contains 'hacker' (and 2 more)");
        hacking.Title.Should().Contain("address: pwn").And.Contain("name: exploit");
        hacking.Weight.Should().Be(3);
    }

    [Fact]
    public void Short_words_need_word_boundaries_and_ignored_words_hide_a_match_inside_them()
    {
        var lists = new WatchLists { Offensive = ["harm"] };
        new WatchlistRules(new WatchlistSettings(), lists).ForName("priya.sharma@gmail.com", null).Should().BeEmpty();
        new WatchlistRules(new WatchlistSettings(), lists).ForName("do.harm@gmail.com", null).Should().ContainSingle();

        var anywhere = new WatchLists { Offensive = ["*harm*"], Ignore = ["sharma"] };
        new WatchlistRules(new WatchlistSettings(), anywhere).ForName("priya.sharma@gmail.com", null).Should().BeEmpty();
        new WatchlistRules(new WatchlistSettings(), anywhere).ForName("selfharm@gmail.com", null).Should().ContainSingle();
        new WatchlistRules(new WatchlistSettings(), anywhere).ForName("sharma.harm@gmail.com", null).Should().ContainSingle("the second 'harm' is not inside 'sharma'");

        WordPattern.Covered("scunthorpe", 1, 4, ["scunthorpe"]).Should().BeTrue();
        WordPattern.Covered("cuntscunthorpe", 0, 4, ["scunthorpe"]).Should().BeFalse();
    }

    [Fact]
    public void Weights_and_words_come_from_the_settings()
    {
        var settings = new WatchlistSettings { HackingWeight = 5, ExtraHacking = ["*darkarts*"], DisposableDomainWeight = 0, ExtraDisposableDomains = ["burner.example"] };
        var rules = new WatchlistRules(settings);
        rules.ForName("hackingisfunn@gmail.com", null).Single().Weight.Should().Be(5);
        rules.ForName("learn.darkarts@gmail.com", null).Single().Text.Should().Be("Address contains 'darkarts'");
        rules.ForName("x@mailinator.com", null).Should().BeEmpty("a weight of 0 turns a kind off");

        var withProvider = new WatchlistRules(new WatchlistSettings { ExtraDisposableDomains = ["burner.example"] });
        withProvider.ForName("x@burner.example", null).Single().Code.Should().Be(WatchlistRules.DisposableDomain);
    }

    [Fact]
    public void Settings_are_read_from_the_watchlist_section_with_defaults_for_the_rest()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Watchlist:ErrorBurstCount"] = "20",
            ["Watchlist:ExtraOffensive:0"] = "*badword*",
        }).Build();
        var s = WatchlistSettings.From(config);
        s.ErrorBurstCount.Should().Be(20);
        s.ErrorBurstMinutes.Should().Be(10);
        s.HackingWeight.Should().Be(3);
        new WatchlistRules(config).ForName("my.badword@gmail.com", null).Single().Code.Should().Be(WatchlistRules.Offensive);
        WatchlistSettings.From(null).CompileFileAccessWeight.Should().Be(4);
    }

    [Fact]
    public void The_default_lists_are_embedded_and_every_entry_parses()
    {
        var lists = WatchLists.Defaults;
        lists.Hacking.Should().Contain("*hacking*");
        lists.DisposableDomains.Should().Contain(["mailinator.com", "10minutemail.com", "guerrillamail.com", "temp-mail.org", "yopmail.com", "trashmail.com", "sharklasers.com"]);
        lists.Offensive.Length.Should().BeInRange(20, 80, "a short list");
        foreach (var entry in lists.Hacking.Concat(lists.Impersonation).Concat(lists.Offensive))
            WordPattern.ParseOne(entry).Should().NotBeNull(entry);
        WordPattern.ParseOne("cunt*")!.How.Should().Be(WordPattern.Mode.Prefix);
        WordPattern.ParseOne("*fuck*")!.How.Should().Be(WordPattern.Mode.Anywhere);
        WordPattern.ParseOne("dick")!.How.Should().Be(WordPattern.Mode.Whole);
    }

    // ── Behaviour pieces ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void An_error_burst_is_the_most_errors_in_any_window()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var spread = Enumerable.Range(0, 12).Select(i => t0.AddMinutes(i * 5));
        AdminWatchlist.MaxInWindow(spread, TimeSpan.FromMinutes(10)).Should().Be(3);
        var burst = Enumerable.Range(0, 12).Select(i => t0.AddSeconds(i * 40)).Concat([t0.AddHours(2)]);
        AdminWatchlist.MaxInWindow(burst, TimeSpan.FromMinutes(10)).Should().Be(12);
        AdminWatchlist.MaxInWindow([], TimeSpan.FromMinutes(10)).Should().Be(0);
    }

    [Fact]
    public void The_connector_allowance_used_up_fast_is_timed_from_the_day_s_first_action()
    {
        var day = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        var fast = Enumerable.Range(0, 40).Select(i => day.AddSeconds(i * 30));                 // 40 in 19.5 min
        var slow = Enumerable.Range(0, 40).Select(i => day.AddDays(-1).AddMinutes(i * 10));    // 40 over 6.5 h
        AdminWatchlist.FastestCap(fast.Concat(slow), 40).Should().Be(TimeSpan.FromSeconds(39 * 30));
        AdminWatchlist.FastestCap(slow, 40).Should().Be(TimeSpan.FromMinutes(390));
        AdminWatchlist.FastestCap(fast.Take(39), 40).Should().BeNull("the cap was never reached");
    }

    [Theory]
    [InlineData("\\write18", null, AdminWatchlist.RunCommand)]
    [InlineData("\\immediate\\write18{ls}", null, AdminWatchlist.RunCommand)]
    [InlineData("\\input{/etc/passwd}", null, AdminWatchlist.ReadFile)]
    [InlineData("\\input", "missing_file", AdminWatchlist.ReadFile)]
    [InlineData("\\openin", null, AdminWatchlist.ReadFile)]
    [InlineData("/etc/hostname", "missing_file", AdminWatchlist.ReadFile)]
    [InlineData("../../secrets.tex", "missing_file", AdminWatchlist.ReadFile)]
    [InlineData("\\write", null, AdminWatchlist.WriteFile)]
    [InlineData("\\catcode", "undefined_control_sequence", AdminWatchlist.HideCommands)]
    [InlineData(null, "unsafe_latex", AdminWatchlist.ReadFile)]
    public void A_compile_token_that_asks_for_files_or_commands_is_said_plainly(string? token, string? category, string text) =>
        AdminWatchlist.CompileAccess(token, category, WatchLists.Defaults.CompileFileAccess)!.Value.Text.Should().Be(text);

    [Theory]
    [InlineData("\\inputenc", "undefined_control_sequence")]
    [InlineData("\\includegraphics", "undefined_control_sequence")]
    [InlineData("figure1.png", "missing_file")]
    [InlineData("/tmp/lilia-compile-1/figure.png", "missing_file")]
    [InlineData("\\foo", "undefined_control_sequence")]
    [InlineData("tikz-cd", "missing_package")]
    [InlineData(null, null)]
    public void Ordinary_compile_errors_are_not_flagged(string? token, string? category) =>
        AdminWatchlist.CompileAccess(token, category, WatchLists.Defaults.CompileFileAccess).Should().BeNull();

    [Fact]
    public void An_import_refused_as_an_archive_or_for_its_size_is_recognised()
    {
        var phrases = WatchLists.Defaults.ImportRefused;
        AdminWatchlist.ImportWasRefused("The file is too large (52 MB, the limit is 25 MB)", phrases).Should().BeTrue();
        AdminWatchlist.ImportWasRefused("Archive rejected: possible zip bomb", phrases).Should().BeTrue();
        AdminWatchlist.ImportWasRefused("Too many files in the archive", phrases).Should().BeTrue();
        AdminWatchlist.ImportWasRefused("Could not parse 'Thesis.docx': unexpected token", phrases).Should().BeFalse();
        AdminWatchlist.ImportWasRefused(null, phrases).Should().BeFalse();
    }

    [Fact]
    public void Accounts_created_minutes_apart_in_one_browser_tab_are_counted()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var created = new Dictionary<string, DateTime> { ["a"] = t0, ["b"] = t0.AddMinutes(4), ["c"] = t0.AddMinutes(9), ["d"] = t0.AddDays(-20), ["e"] = t0 };
        var pairs = new[] { ("tab-1", "a"), ("tab-1", "b"), ("tab-1", "c"), ("tab-1", "a"), ("tab-1", "d"), ("tab-2", "e") };
        var shared = AdminWatchlist.SharedTabs(pairs, created, TimeSpan.FromMinutes(30));
        shared.Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 2, ["b"] = 2, ["c"] = 2 });
    }
}
