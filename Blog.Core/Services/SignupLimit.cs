using System.Collections.Concurrent;

namespace Blog.Core.Services;

/// <summary>
/// Limits on the public newsletter sign-up, which sends an email to whatever address is typed in.
/// Without a limit the form was a free way to send confirmation mail to someone else's inbox, as often
/// as a script liked, from the site's own mail server (and its sender reputation).
/// <list type="bullet">
/// <item>Each public address may submit <see cref="PerAddress"/> sign-ups in <see cref="AddressWindow"/>.</item>
/// <item>Each email address receives at most <see cref="MailsPerEmail"/> confirmation mails in <see cref="EmailWindow"/>,
/// whoever asks. Past that the reader sees the usual reply and no mail is sent, so the limit reveals nothing.</item>
/// </list>
/// In memory, bounded, thread-safe; the clock is passed in. Pure apart from its own state.
/// </summary>
public sealed class SignupLimit
{
    public const int PerAddress = 5;
    public static readonly TimeSpan AddressWindow = TimeSpan.FromMinutes(10);
    public const int MailsPerEmail = 3;
    public static readonly TimeSpan EmailWindow = TimeSpan.FromHours(24);
    public const int MaxTracked = 20_000;

    public const string Refusal = "Too many sign-ups from your address. Wait a few minutes and try again.";

    private readonly SlidingWindow _addresses = new(PerAddress, AddressWindow, MaxTracked);
    private readonly SlidingWindow _emails = new(MailsPerEmail, EmailWindow, MaxTracked);

    /// <summary>Counts a submission from this address. False when the address is over its limit.
    /// Loopback, private and unknown addresses are never limited.</summary>
    public bool AllowSubmission(string? address, DateTime nowUtc) =>
        string.IsNullOrEmpty(address) || !CrawlerVerification.IsCheckableAddress(address) || _addresses.TryTake(address, nowUtc);

    /// <summary>Counts a confirmation mail to this email address. False when it has had its share today.</summary>
    public bool AllowMail(string? email, DateTime nowUtc)
    {
        var key = (email ?? "").Trim().ToLowerInvariant();
        return key.Length > 0 && _emails.TryTake(key, nowUtc);
    }

    /// <summary>A bounded map of key to recent timestamps.</summary>
    private sealed class SlidingWindow(int limit, TimeSpan window, int maxTracked)
    {
        private readonly ConcurrentDictionary<string, List<DateTime>> _hits = new(StringComparer.Ordinal);

        public bool TryTake(string key, DateTime nowUtc)
        {
            if (_hits.Count >= maxTracked && !_hits.ContainsKey(key)) Prune(nowUtc);
            if (_hits.Count >= maxTracked && !_hits.ContainsKey(key)) return false;   // full of live entries: refuse rather than grow

            var list = _hits.GetOrAdd(key, _ => new List<DateTime>());
            lock (list)
            {
                list.RemoveAll(t => nowUtc - t >= window);
                if (list.Count >= limit) return false;
                list.Add(nowUtc);
                return true;
            }
        }

        private void Prune(DateTime nowUtc)
        {
            foreach (var (key, list) in _hits)
            {
                bool dead;
                lock (list) dead = list.All(t => nowUtc - t >= window);
                if (dead) _hits.TryRemove(key, out _);
            }
        }
    }
}
