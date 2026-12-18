using System.Collections.Concurrent;
using RMS_BACKEND.Models;

namespace RMS_BACKEND.Services
{
    public sealed class PriorityInfo
    {
        public string Level { get; set; } = "Normal";
        public int Score { get; set; }
        public string Reason { get; set; } = "Standard review queue";
        public bool IsManual { get; set; }
        public string? ManualReason { get; set; }
    }

    public sealed class ManualPriorityOverride
    {
        public string Level { get; set; } = "Normal";
        public string Reason { get; set; } = string.Empty;
        public int UpdatedByEmployeeId { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    public interface ILeavePriorityService
    {
        PriorityInfo EvaluatePriority(Transaction transaction, DateTime? referenceNow = null);
        int GetPriorityRank(string? level);
        ManualPriorityOverride SetManualPriority(int transactionId, string level, string reason, int actorEmployeeId);
        bool TryGetManualOverride(int transactionId, out ManualPriorityOverride? overrideInfo);
    }

    /// <summary>
    /// Simple, deterministic priority classifier for pending leave requests.
    /// Designed to be easy for a Junior Developer to read and trace.
    /// </summary>
    public class LeavePriorityService : ILeavePriorityService
    {
        private static readonly ConcurrentDictionary<int, ManualPriorityOverride> ManualOverrides = new();

        public ManualPriorityOverride SetManualPriority(int transactionId, string level, string reason, int actorEmployeeId)
        {
            var normalizedLevel = NormalizeLevel(level);
            var entry = new ManualPriorityOverride
            {
                Level = normalizedLevel,
                Reason = reason.Trim(),
                UpdatedByEmployeeId = actorEmployeeId,
                UpdatedAtUtc = DateTime.UtcNow
            };

            ManualOverrides[transactionId] = entry;
            return entry;
        }

        public bool TryGetManualOverride(int transactionId, out ManualPriorityOverride? overrideInfo)
        {
            return ManualOverrides.TryGetValue(transactionId, out overrideInfo);
        }

        public int GetPriorityRank(string? level)
        {
            return NormalizeLevel(level) switch
            {
                "Urgent" => 1,
                "High Priority" => 2,
                "Normal" => 3,
                "Low Priority" => 4,
                _ => 3
            };
        }

        public PriorityInfo EvaluatePriority(Transaction transaction, DateTime? referenceNow = null)
        {
            var now = referenceNow ?? DateTime.Now;
            var today = now.Date;
            var startDay = transaction.StartDate.Date;

            var reasons = new List<string>();
            int score = 0;

            var typeName = transaction.TransactionType?.Name?.Trim() ?? string.Empty;
            var lowerTypeName = typeName.ToLowerInvariant();
            var rationaleText = transaction.LeaveRationale?.ToLowerInvariant() ?? string.Empty;

            // 1. Check leave type policy (e.g., emergency / urgent leave types)
            bool isEmergencyType = lowerTypeName.Contains("emergency") || lowerTypeName.Contains("urgent");
            bool hasUrgentKeyword = rationaleText.Contains("emergency") || rationaleText.Contains("urgent");

            if (isEmergencyType)
            {
                score += 40;
                reasons.Add("Emergency Leave Type");
            }
            else if (hasUrgentKeyword)
            {
                score += 20;
                reasons.Add("Marked Urgent in Request");
            }

            // 2. Check how soon the leave starts
            int daysUntilStart = (startDay - today).Days;
            if (daysUntilStart <= 0)
            {
                score += 30;
                reasons.Add("Starts Today");
            }
            else if (daysUntilStart == 1)
            {
                score += 20;
                reasons.Add("Starts Tomorrow");
            }
            else if (daysUntilStart <= 3)
            {
                score += 10;
                reasons.Add("Starts Within 3 Days");
            }

            // 3. Check waiting time since submission so older requests are not forgotten
            var createdDate = transaction.CreationDate == default ? now.Date : transaction.CreationDate.Date;
            int waitingDays = Math.Max(0, (today - createdDate).Days);
            if (waitingDays >= 5)
            {
                score += 20;
                reasons.Add($"Waiting {waitingDays} Days");
            }
            else if (waitingDays >= 2)
            {
                score += 10;
                reasons.Add($"Waiting {waitingDays} Days");
            }

            string automaticLevel = ScoreToLevel(score);
            if (reasons.Count == 0)
            {
                reasons.Add("Standard Request");
            }

            // Apply manual priority override if set by authorized Manager/HR
            if (ManualOverrides.TryGetValue(transaction.Id, out var manualOverride))
            {
                var manualScore = LevelToMinimumScore(manualOverride.Level);
                var combinedReasons = new List<string> { $"Manual Override ({manualOverride.Reason})" };
                combinedReasons.AddRange(reasons);

                return new PriorityInfo
                {
                    Level = manualOverride.Level,
                    Score = Math.Max(score, manualScore),
                    Reason = string.Join(" • ", combinedReasons),
                    IsManual = true,
                    ManualReason = manualOverride.Reason
                };
            }

            return new PriorityInfo
            {
                Level = automaticLevel,
                Score = score,
                Reason = string.Join(" • ", reasons),
                IsManual = false,
                ManualReason = null
            };
        }

        private static string ScoreToLevel(int score)
        {
            if (score >= 60) return "Urgent";
            if (score >= 35) return "High Priority";
            if (score >= 15) return "Normal";
            return "Low Priority";
        }

        private static int LevelToMinimumScore(string level)
        {
            return level switch
            {
                "Urgent" => 60,
                "High Priority" => 35,
                "Normal" => 15,
                "Low Priority" => 5,
                _ => 15
            };
        }

        private static string NormalizeLevel(string? level)
        {
            if (string.IsNullOrWhiteSpace(level))
                throw new ArgumentException("Priority level is required.");

            var trimmed = level.Trim().ToLowerInvariant();
            return trimmed switch
            {
                "urgent" => "Urgent",
                "high" or "high priority" or "highpriority" => "High Priority",
                "normal" or "medium" => "Normal",
                "low" or "low priority" or "lowpriority" => "Low Priority",
                _ => throw new ArgumentException("Invalid priority level. Allowed values: Urgent, High Priority, Normal, Low Priority.")
            };
        }
    }
}