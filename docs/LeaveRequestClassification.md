# Leave Request Classification & Priority

## 1. Feature Overview
This feature classifies pending leave requests into four clear priority levels (**Urgent**, **High Priority**, **Normal**, and **Low Priority**) and sorts pending requests so reviewers see urgent items first while keeping older waiting requests visible.

## 2. Feature Purpose
Managers and HR previously reviewed team and organization requests using basic list ordering. Grouping and sorting pending requests by priority, urgency, and waiting time helps reviewers organize their review queue without automatically approving or rejecting requests.

## 3. How the Feature Works
When leave requests are mapped to `TransactionResponseDto`, `LeavePriorityService.EvaluatePriority` calculates a simple, deterministic priority score based on:
- Leave type (e.g., emergency/urgent leave type or explicit urgent wording in the request).
- Proximity of `StartDate` to today (`Starts Today`, `Starts Tomorrow`, `Starts Within 3 Days`).
- Waiting time since `CreationDate` so older pending requests are not overlooked.
- Optional manual priority overrides set by an authorized Manager, HR, or Board user along with a recorded reason.

Pending requests (`Pending` and `Pending HR`) are sorted by priority rank (`Urgent` -> `High Priority` -> `Normal` -> `Low Priority`), with earliest `CreationDate` acting as a tie-breaker.

## 4. Business Rules
- Priority classification never auto-approves or auto-rejects requests; final decisions stay with authorized reviewers.
- Sensitive personal information is not used to compute priority.
- Missing medical documents do not lower priority; document rules remain separate.
- Finalized requests (approved, rejected, cancelled) are not prioritized ahead of active pending reviews.
- Priority is a review aid and does not judge who "deserves" leave more.

## 5. User Roles and Permissions
- **Employee**: Can view their own requests; cannot manually adjust request priority.
- **Manager**: Can view team requests with priority badges and explanations, filter/sort them, and manually adjust priority for pending requests in their team.
- **HR / Board**: Can view organization-wide requests with priority details, filter/sort them, and manually adjust priority for pending requests.

## 6. Database Changes
No database schema changes or migrations were added in this feature. Existing `Transactions`, `TransactionTypes`, `Statuses`, and `Employees` tables are reused as-is.

## 7. Models and DTOs Added or Modified
- Added `PriorityInfo` and `ManualPriorityOverride` models in `RMS_BACKEND/Services/LeavePriorityService.cs`.
- Modified `TransactionResponseDto` in `RMS_BACKEND/DTOs/TransactionDtos.cs` to include `PriorityLevel`, `PriorityScore`, `PriorityReason`, `IsPriorityManual`, and `ManualPriorityReason`.
- Added `UpdatePriorityRequestDto` in `RMS_BACKEND/DTOs/TransactionDtos.cs`.

## 8. Controllers and Services Added or Modified
- Added `ILeavePriorityService` and `LeavePriorityService` in `RMS_BACKEND/Services/LeavePriorityService.cs`.
- Modified `TransactionService` in `RMS_BACKEND/Services/TransactionService.cs` to populate priority fields, sort pending requests by priority and submission date, and enforce permissions in `SetRequestPriorityAsync`.
- Modified `TransactionsController` in `RMS_BACKEND/Controllers/TransactionsController.cs` to add `POST /api/transactions/{id}/priority`.

## 9. API Endpoints or UI Changes
- **Backend Endpoint**: `POST /api/transactions/{id}/priority` (requires `Manager,HR,Board` role, accepts `PriorityLevel` and `Reason`).
- **Frontend Changes**:
  - Updated `requestService.js` with `setPriority(id, priorityLevel, reason)`.
  - Updated `status.js` with priority helpers (`PRIORITY_LEVELS`, `priorityRank`, `priorityBadgeStyle`, `compareRequestsByPriority`).
  - Updated `TeamRequests.jsx`, `AllRequests.jsx`, and `HRRequests.jsx` to show priority badges and explanations, filter by priority and submission date, sort pending requests by priority or submission date, and allow manual priority adjustment on pending requests.

## 10. Notification Behavior
This feature does not send external or push notifications; it surfaces priority labels and reasons directly in the review screens.

## 11. Important Edge Cases
- Request starting today receives `Starts Today` urgency boost.
- Request starting tomorrow receives `Starts Tomorrow` urgency boost.
- Two pending requests with the same priority level are ordered by earliest `CreationDate` first.
- An employee attempting to call the manual priority endpoint is rejected with `403 Forbidden`.
- Manual priority changes require a non-empty reason and only apply to non-final pending requests.

## 12. Testing Instructions
1. Run `dotnet build` and `dotnet test` in the backend solution.
2. Submit or inspect pending requests with different start dates (today, tomorrow, future) and submission dates to verify sorting and explanations.
3. Test filtering by priority, leave type, department, start/end date, and submission date.
4. Test adjusting priority as a Manager/HR user with a valid reason, and verify an Employee role cannot adjust priority.

## 13. Any Assumptions or Limitations
- Manual priority overrides are currently stored in-memory via `LeavePriorityService` so no database migration is required in this sprint; persisting overrides in a dedicated database table can be done in a later iteration if durable storage across restarts is needed.
- Leave type urgency checks look for emergency/urgent naming conventions on `TransactionType.Name` and explicit urgent wording in `LeaveRationale`.