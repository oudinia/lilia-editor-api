using System.Security.Claims;
using FluentAssertions;
using Lilia.Api.Middleware;
using Lilia.Api.Services;
using Lilia.Core.DTOs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lilia.Api.Tests.Features.Accounts;

/// <summary>
/// A new account's first page sends seven requests at once (29 Nov 2026). Each used to ask Stytch for the address and
/// insert the user row: six lost on PK_users, logged as errors, and the first answers took 3 to 6 seconds. One request
/// does the first sync now; the others wait for it and go on.
/// </summary>
public class FirstSyncOnceTests
{
    private sealed class SlowStytch : IStytchUserLookup
    {
        public int Calls;
        public async Task<StytchUserInfo?> FindAsync(string userId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(150, ct);   // Stytch's answer takes a while: the window the race lived in
            return new StytchUserInfo("ada@example.org", "Ada");
        }
    }

    private sealed class Users : IUserService
    {
        public int Creates;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, UserDto> _byId = new();
        public Task<UserDto?> GetUserAsync(string userId) => Task.FromResult(_byId.GetValueOrDefault(userId));
        public Task<UserDto?> GetUserByEmailAsync(string email) =>
            Task.FromResult(_byId.Values.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));
        public async Task<UserDto> CreateOrUpdateUserAsync(CreateOrUpdateUserDto dto)
        {
            Interlocked.Increment(ref Creates);
            await Task.Delay(50);
            var u = new UserDto(dto.Id, dto.Email, dto.Name, dto.Image, DateTime.UtcNow);
            _byId[dto.Id] = u;
            return u;
        }
    }

    private static DefaultHttpContext SignedIn(string userId) => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", userId) }, "Bearer")),
    };

    [Fact]
    public async Task Seven_requests_at_once_sync_a_new_user_once_and_all_go_on()
    {
        var stytch = new SlowStytch();
        var users = new Users();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var reached = 0;
        var sync = new UserSyncMiddleware(_ => { Interlocked.Increment(ref reached); return Task.CompletedTask; }, NullLogger<UserSyncMiddleware>.Instance);

        await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => Task.Run(() => sync.InvokeAsync(SignedIn("user-live-new"), users, cache, stytch))));

        users.Creates.Should().Be(1, "one request creates the row; the others find it done");
        stytch.Calls.Should().Be(1, "Stytch is asked once for the address");
        reached.Should().Be(7, "every request goes on to its handler");

        // A later request finds the cache and does nothing more.
        await sync.InvokeAsync(SignedIn("user-live-new"), users, cache, stytch);
        users.Creates.Should().Be(1);
        reached.Should().Be(8);
    }

    [Fact]
    public async Task Two_different_users_do_not_wait_for_each_other()
    {
        var stytch = new SlowStytch();
        var users = new Users();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var sync = new UserSyncMiddleware(_ => Task.CompletedTask, NullLogger<UserSyncMiddleware>.Instance);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(
            Task.Run(() => sync.InvokeAsync(SignedIn("user-live-a"), users, cache, new SlowStytchFor("a@example.org"))),
            Task.Run(() => sync.InvokeAsync(SignedIn("user-live-b"), users, cache, new SlowStytchFor("b@example.org"))));
        watch.Stop();

        users.Creates.Should().Be(2);
        watch.ElapsedMilliseconds.Should().BeLessThan(380, "the two syncs (about 200 ms each) run side by side");
    }

    private sealed class SlowStytchFor(string email) : IStytchUserLookup
    {
        public async Task<StytchUserInfo?> FindAsync(string userId, CancellationToken ct = default)
        {
            await Task.Delay(150, ct);
            return new StytchUserInfo(email, null);
        }
    }

    [Fact]
    public async Task A_failed_sync_frees_the_gate_for_the_next_request()
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var sync = new UserSyncMiddleware(_ => Task.CompletedTask, NullLogger<UserSyncMiddleware>.Instance);
        var failing = new FailingOnce();

        var first = async () => await sync.InvokeAsync(SignedIn("user-live-c"), failing, cache, new SlowStytchFor("c@example.org"));
        await first.Should().ThrowAsync<InvalidOperationException>();
        await sync.InvokeAsync(SignedIn("user-live-c"), failing, cache, new SlowStytchFor("c@example.org"));
        failing.Creates.Should().Be(2);
    }

    private sealed class FailingOnce : IUserService
    {
        public int Creates;
        public Task<UserDto?> GetUserAsync(string userId) => Task.FromResult<UserDto?>(null);
        public Task<UserDto?> GetUserByEmailAsync(string email) => Task.FromResult<UserDto?>(null);
        public Task<UserDto> CreateOrUpdateUserAsync(CreateOrUpdateUserDto dto)
        {
            if (Interlocked.Increment(ref Creates) == 1) throw new InvalidOperationException("the database said no");
            return Task.FromResult(new UserDto(dto.Id, dto.Email, dto.Name, dto.Image, DateTime.UtcNow));
        }
    }
}
