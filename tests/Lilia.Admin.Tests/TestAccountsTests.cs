using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The rule that tells a test account from a real user (29 Nov 2026: the launch bot found the console's counts
/// mixing both). No database: the addresses, the staff list, the operator's mark, and the patterns as ILIKE.
/// </summary>
public class TestAccountsTests
{
    private static bool Test(string email, string id = "user-live-1", string? mark = null, params string[] staff) =>
        TestAccounts.IsTest(email, id, TestAccounts.Defaults, staff, mark);

    [Theory]
    [InlineData("zayd@liliaeditor.com")]
    [InlineData("e2e@dev.liliaeditor.com")]
    [InlineData("probe@auth.liliaeditor.com")]
    [InlineData("old@legacy.liliaeditor.com")]
    [InlineData("grok@mail.grokbot.com")]
    [InlineData("grok+launch-27nov@mail.grokbot.com")]
    [InlineData("seed@lilia.internal")]
    [InlineData("adm-x@lilia.test")]
    [InlineData("oussama.dinia@gmail.com")]
    [InlineData("oussama.dinia+pro@gmail.com")]
    [InlineData("oussama-dinia@outlook.fr")]
    [InlineData("Oussama.Dinia@GMAIL.com")]
    [InlineData("QA@LiliaEditor.COM")]
    public void Lilia_s_own_addresses_the_bot_s_and_the_owner_s_are_test_accounts(string email) =>
        Test(email).Should().BeTrue(email);

    [Theory]
    [InlineData("marie.curie@sorbonne.fr")]
    [InlineData("someone@gmail.com")]
    [InlineData("grok@grokbot.com")]                  // the bot's mailbox is mail.grokbot.com
    [InlineData("author@notliliaeditor.com")]         // a domain that only ends like Lilia's
    [InlineData("author@liliaeditor.com.example.org")]
    [InlineData("dinia.oussama@gmail.com")]
    [InlineData("m.oussama.dinia@gmail.com")]         // the local part must start with it
    [InlineData("liliaeditor.com@gmail.com")]
    [InlineData("")]
    public void Other_addresses_are_real(string email) => Test(email).Should().BeFalse(email);

    [Fact]
    public void The_user_test_id_prefix_alone_does_not_make_a_test_account()
    {
        // The owner's real account has such an id.
        Test("someone@gmail.com", id: "user-test-0a1b2c3d").Should().BeFalse();
    }

    [Fact]
    public void A_staff_id_is_a_test_account_and_the_operator_s_mark_wins_over_everything()
    {
        Test("someone@gmail.com", id: "staff-1", staff: ["staff-1"]).Should().BeTrue();
        Test("someone@gmail.com", id: "staff-2", staff: ["staff-1"]).Should().BeFalse();

        Test("oussama.dinia@gmail.com", mark: AccountMark.Real).Should().BeFalse("marked real");
        Test("someone@gmail.com", id: "staff-1", mark: AccountMark.Real, staff: ["staff-1"]).Should().BeFalse("marked real");
        Test("marie.curie@sorbonne.fr", mark: AccountMark.Test).Should().BeTrue("marked test");
    }

    [Fact]
    public void The_patterns_become_ILIKE_patterns_with_their_wildcards_escaped()
    {
        TestAccounts.Like(["@lilia.test", "oussama.dinia*"]).Should().Equal("%@lilia.test", "%@%.lilia.test", "oussama.dinia%@%");
        TestAccounts.Like(["qa_bot*", "@100%.test", " ", "x"]).Should().Equal("qa\\_bot%@%", "%@100\\%.test", "%@%.100\\%.test");
    }

    [Fact]
    public void Patterns_come_from_configuration_and_the_defaults_stand_when_none_is_set()
    {
        new TestAccountRule(null).Patterns.Should().Equal(TestAccounts.Defaults);
        new TestAccountRule(new ConfigurationBuilder().Build()).Patterns.Should().Equal(TestAccounts.Defaults);

        var rule = new TestAccountRule(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Admin:TestAccountPatterns:0"] = "@qa.example",
            ["Admin:TestAccountPatterns:1"] = "robot*",
            ["Entitlements:StaffUserIds:0"] = "staff-9",
        }).Build());
        rule.IsTest("a@qa.example", "u1").Should().BeTrue();
        rule.IsTest("robot7@gmail.com", "u2").Should().BeTrue();
        rule.IsTest("someone@gmail.com", "staff-9").Should().BeTrue();
        rule.IsTest("zayd@liliaeditor.com", "u3").Should().BeFalse("the configured patterns replace the defaults");
    }
}
