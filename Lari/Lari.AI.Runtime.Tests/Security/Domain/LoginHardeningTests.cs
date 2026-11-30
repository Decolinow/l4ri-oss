using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Security.Domain;

public sealed class LoginHardeningTests
{
    private const string CorrectPassword = "CorrectPass!123";

    [Fact]
    public async Task AuthenticateAsync_UnknownAccount_RunsThePasswordHashPath()
    {
        var hasher = new RecordingPasswordHasher();
        var authentication = new PasswordAuthenticationService(
            new InMemoryUserAccessStore(),
            new InMemoryAuthenticationSessionStore(),
            passwordHasher: hasher);

        var result = await authentication.AuthenticateAsync(
            "tenant-1",
            "nobody@example.com",
            "guess-123",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(result);
        // An unknown identifier must spend the same KDF work as a known one,
        // otherwise response timing reveals which accounts exist.
        Assert.Single(hasher.IterationCounts);
    }

    [Fact]
    public async Task AuthenticateAsync_ParallelWrongPasswords_CannotExceedTheLockoutThreshold()
    {
        // Reads observe the state as it was when the read started, and every
        // call is slow. Without serialized counter updates, every parallel
        // guess reads the same stale count and the lockout is never reached.
        var attempts = new DelayedLoginAttemptStore(
            new InMemoryLoginAttemptStore(),
            TimeSpan.FromMilliseconds(100));
        var users = new InMemoryUserAccessStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            attempts);
        await authentication.RegisterAsync(
            new RegisterUserCommand("tenant-1", "victim@example.com", "Victim", CorrectPassword),
            cancellationToken: TestContext.Current.CancellationToken);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            authentication.AuthenticateAsync(
                "tenant-1",
                "victim@example.com",
                "wrong-password",
                cancellationToken: TestContext.Current.CancellationToken).AsTask()));

        Assert.True(attempts.MaxFailureCountWritten <= 5, $"Failure count reached {attempts.MaxFailureCountWritten}.");
        var lockedOutEvenWithCorrectPassword = await authentication.AuthenticateAsync(
            "tenant-1",
            "victim@example.com",
            CorrectPassword,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(lockedOutEvenWithCorrectPassword);
    }

    [Fact]
    public async Task InMemoryLoginAttemptStore_EvictsEntriesAfterTheirLifetime()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryLoginAttemptStore(clock, TimeSpan.FromMinutes(15));
        var ct = TestContext.Current.CancellationToken;
        await store.SetAsync("tenant-1:victim@example.com", new LoginAttemptState(3, null), ct);

        Assert.NotNull(await store.GetAsync("tenant-1:victim@example.com", ct));

        clock.Advance(TimeSpan.FromMinutes(16));

        Assert.Null(await store.GetAsync("tenant-1:victim@example.com", ct));
    }

    private sealed class RecordingPasswordHasher : IPasswordHasher
    {
        public List<int> IterationCounts { get; } = [];

        public byte[] Hash(string password, byte[] salt, int iterations)
        {
            lock (IterationCounts)
            {
                IterationCounts.Add(iterations);
            }

            return Pbkdf2PasswordHasher.Instance.Hash(password, salt, iterations);
        }
    }

    private sealed class DelayedLoginAttemptStore(ILoginAttemptStore inner, TimeSpan latency) : ILoginAttemptStore
    {
        private readonly object _gate = new();
        private int _maxFailureCountWritten;

        public int MaxFailureCountWritten
        {
            get
            {
                lock (_gate)
                {
                    return _maxFailureCountWritten;
                }
            }
        }

        public async ValueTask<LoginAttemptState?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.GetAsync(key, cancellationToken);
            await Task.Delay(latency, cancellationToken);
            return snapshot;
        }

        public async ValueTask SetAsync(string key, LoginAttemptState state, CancellationToken cancellationToken = default)
        {
            await Task.Delay(latency, cancellationToken);
            lock (_gate)
            {
                _maxFailureCountWritten = Math.Max(_maxFailureCountWritten, state.FailureCount);
            }

            await inner.SetAsync(key, state, cancellationToken);
        }

        public ValueTask ResetAsync(string key, CancellationToken cancellationToken = default)
            => inner.ResetAsync(key, cancellationToken);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
