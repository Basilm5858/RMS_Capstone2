namespace RMS_BACKEND.Models
{
    /// <summary>
    /// Tracks per-account login throttling windows in dbo.LoginAttempts.
    /// Schema ownership resides in EF Core; runtime throttling writes remain atomic SQL in LoginAttemptGuard.
    /// </summary>
    public class LoginAttempt
    {
        public byte[] AccountHash { get; set; } = Array.Empty<byte>();
        public DateTime WindowStartUtc { get; set; }
        public int AttemptCount { get; set; }
    }
}
