using System.Linq.Expressions;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>Which accounts a list or a count takes: everyone, real people only, or test accounts only.</summary>
public enum AccountFilter { All, Real, Test }

/// <summary>
/// The one rule that says an account is a test account, not a real user (29 Nov 2026: the launch bot found the
/// console's counts mixing Lilia's own accounts, the bot's and the owner's with the people who signed up, and no way
/// to tell them apart). By the email address, or by the staff list (<c>Entitlements:StaffUserIds</c>); never by the
/// <c>user-test-</c> id prefix, which the owner's real account carries.
///
/// A pattern (<c>Admin:TestAccountPatterns</c>, <see cref="Defaults"/> when unset) is one of two forms, without regard
/// to case:
/// <list type="bullet">
/// <item><c>@domain</c>: the address is at that domain or one of its subdomains (<c>@liliaeditor.com</c> also takes
/// <c>@dev.liliaeditor.com</c>); a <c>+tag</c> in the local part changes nothing.</item>
/// <item><c>prefix*</c>: the local part starts with it, at any domain (<c>oussama.dinia*</c>).</item>
/// </list>
/// The same patterns are given to the database as ILIKE patterns (<see cref="Like"/>), so a filter and a count agree
/// with the badge on a row.
/// </summary>
public static class TestAccounts
{
    public static readonly string[] Defaults =
    [
        "@liliaeditor.com", "@mail.grokbot.com", "@lilia.internal", "@lilia.test", "oussama.dinia*", "oussama-dinia*",
    ];

    /// <summary>Whether the address matches one of the patterns.</summary>
    public static bool Matches(string? email, IEnumerable<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        email = email.Trim();
        var at = email.LastIndexOf('@');
        var local = at < 0 ? email : email[..at];
        var domain = at < 0 ? "" : email[(at + 1)..];
        foreach (var raw in patterns)
        {
            var p = raw.Trim();
            if (p.Length < 2) continue;
            if (p[0] == '@')
            {
                var d = p[1..];
                if (domain.Equals(d, StringComparison.OrdinalIgnoreCase) || domain.EndsWith("." + d, StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (p[^1] == '*' && local.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Test or real: the operator's mark first, then the staff list, then the address.</summary>
    public static bool IsTest(string? email, string id, IEnumerable<string> patterns, IEnumerable<string> staffIds, string? mark = null) =>
        mark switch
        {
            AccountMark.Test => true,
            AccountMark.Real => false,
            _ => staffIds.Contains(id, StringComparer.Ordinal) || Matches(email, patterns),
        };

    /// <summary>The patterns as ILIKE patterns on the whole address (two for a domain: itself and its subdomains).</summary>
    public static string[] Like(IEnumerable<string> patterns)
    {
        var like = new List<string>();
        foreach (var raw in patterns)
        {
            var p = raw.Trim();
            if (p.Length < 2) continue;
            if (p[0] == '@')
            {
                like.Add("%@" + Escape(p[1..]));
                like.Add("%@%." + Escape(p[1..]));
            }
            else if (p[^1] == '*') like.Add(Escape(p[..^1]) + "%@%");
        }
        return [.. like];
    }

    // LIKE's own wildcards, taken literally (Postgres escapes with a backslash by default).
    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

/// <summary>
/// <see cref="TestAccounts"/> with this console's settings: the patterns, the staff ids, and the same rule as a
/// database filter (with the operator's marks, <see cref="AccountMark"/>).
/// </summary>
public sealed class TestAccountRule
{
    public IReadOnlyList<string> Patterns { get; }
    public IReadOnlyList<string> StaffIds { get; }
    private readonly string[] _like;

    public TestAccountRule(IConfiguration? configuration)
    {
        var configured = configuration?.GetSection("Admin:TestAccountPatterns").Get<string[]>();
        Patterns = configured is { Length: > 0 } ? configured : TestAccounts.Defaults;
        StaffIds = configuration?.GetSection("Entitlements:StaffUserIds").Get<string[]>() ?? [];
        _like = TestAccounts.Like(Patterns);
    }

    public bool IsTest(string? email, string id, string? mark = null) => TestAccounts.IsTest(email, id, Patterns, StaffIds, mark);

    /// <summary>The rule in the database: marked test, or not marked real and on the staff list or matching a pattern.</summary>
    public Expression<Func<User, bool>> Test(LiliaDbContext db)
    {
        var like = _like;
        var staff = StaffIds.ToArray();
        return u => db.AccountMarks.Any(m => m.UserId == u.Id && m.Kind == AccountMark.Test)
            || (!db.AccountMarks.Any(m => m.UserId == u.Id && m.Kind == AccountMark.Real)
                && (staff.Contains(u.Id) || like.Any(p => EF.Functions.ILike(u.Email, p))));
    }

    public Expression<Func<User, bool>> Real(LiliaDbContext db)
    {
        var test = Test(db);
        return Expression.Lambda<Func<User, bool>>(Expression.Not(test.Body), test.Parameters);
    }

    public IQueryable<User> Apply(IQueryable<User> users, LiliaDbContext db, AccountFilter filter) => filter switch
    {
        AccountFilter.Real => users.Where(Real(db)),
        AccountFilter.Test => users.Where(Test(db)),
        _ => users,
    };

    /// <summary>The ids of the test accounts: a short list, to leave their activity out of counts made in memory.</summary>
    public async Task<HashSet<string>> TestIdsAsync(LiliaDbContext db, CancellationToken ct = default) =>
        (await db.Users.AsNoTracking().Where(Test(db)).Select(u => u.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
}
