using System.Reflection;
using FluentAssertions;
using Lilia.Api.Controllers;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lilia.Api.Tests.Shared;

/// <summary>
/// 12 Dec 2026: `POST /api/typst/preview` compiled any signed-in user's Typst outside the compile sandbox.
/// It was removed on the owner's yes; it must not come back.
/// </summary>
public class TypstOpenPreviewRemovedTests
{
    [Fact]
    public void TypstController_has_no_post_action()
    {
        var posts = typeof(TypstController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpPostAttribute>().Any())
            .Select(m => m.Name);
        posts.Should().BeEmpty();
    }
}
