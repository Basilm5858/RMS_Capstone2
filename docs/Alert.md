# Leave Balance Alerts

## 1. Feature Overview
Leave Balance Alerts monitors employee leave balances using the existing balance calculation service and surfaces notifications when remaining leave is low, critical, or exhausted, while giving HR visibility and configurable thresholds.

## 2. Feature Purpose
Employees should be informed when their available leave balance runs low or reaches zero, and HR needs a clear list of employees with low, critical, or exhausted balances without sending duplicate alerts on every page load.

## 3. How the Feature Works
`LeaveBalanceAlertService` reuses `ILeaveBalanceService` to read authoritative remaining balances, classifies each balance against configurable `Low`, `Critical`, and `Exhausted` thresholds, tracks the last alert state per employee to suppress duplicate notifications at the same threshold, and allows re-alerting if the balance increases above the threshold and crosses it again.

## 4. Business Rules
- Reuses `ILeaveBalanceService` as the single source of truth for balance calculation (accounting for accrual, probation, approved leave, and adjustments).
- Avoids duplicate alerts when repeated checks find the same threshold condition without recovery.
- Resets normal state when balance rises above alert thresholds so a subsequent drop can trigger an alert again.
- Does not invent new leave expiry or carry-forward policies that are not in the system.
- Enforces role authorization (`HR`/`Board` for organization-wide alerts and threshold updates; authenticated user for their own alerts).

## 5. User Roles and Permissions
- **Employee / Manager**: Can check their own personal leave balance alerts (`GET /api/leavebalance/my-alerts`).
- **HR / Board**: Can view organization-wide balance alerts (`GET /api/leavebalance/alerts`) and read/update alert thresholds (`GET` / `PUT /api/leavebalance/alert-thresholds`).

## 6. Database Changes
No database schema changes or migrations were added in this feature. Existing balance queries in `LeaveBalanceService` are reused directly.

## 7. Models and DTOs Added or Modified
- Added `AlertThresholdsDto`, `LeaveBalanceAlertItemDto`, and `LeaveBalanceAlertsResponseDto` in `RMS_BACKEND/DTOs/AlertDtos.cs`.

## 8. Controllers and Services Added or Modified
- Added `ILeaveBalanceAlertService` and `LeaveBalanceAlertService` in `RMS_BACKEND/Services/LeaveBalanceAlertService.cs`.
- Modified `LeaveBalanceController` in `RMS_BACKEND/Controllers/LeaveBalanceController.cs` to expose `/my-alerts`, `/alerts`, and `/alert-thresholds`.

## 9. API Endpoints or UI Changes
- **Backend Endpoints**:
  - `GET /api/leavebalance/my-alerts`
  - `GET /api/leavebalance/alerts` (`HR,Board`)
  - `GET /api/leavebalance/alert-thresholds` (`HR,Board`)
  - `PUT /api/leavebalance/alert-thresholds` (`HR,Board`)
- **Frontend Changes**:
  - Updated `leaveBalanceService.js` with alert and threshold API calls.
  - Updated `LeaveBalance.jsx` to display personal balance alerts and, for HR/Board, display the alerts table and threshold configuration form.

## 10. Notification Behavior
Notifications are exposed via the balance alert endpoints and rendered in-app on the Leave Balance page, with duplicate suppression tracked per employee.

## 11. Important Edge Cases
- Balance equal to or below `ExhaustedThreshold` is marked `Exhausted`.
- Balance equal to or below `CriticalThreshold` is marked `Critical`.
- Balance equal to or below `LowThreshold` is marked `Low`.
- Repeated checks at the same balance/threshold suppress duplicate alerts.
- Balance increasing above the threshold resets normal state and allows a new alert if it later drops again.
- Non-HR users attempting to view all HR alerts or update thresholds receive `403 Forbidden`.

## 12. Testing Instructions
1. Run `dotnet build` and `dotnet test`.
2. Check `/api/leavebalance/my-alerts` for an employee with low, critical, or zero balance.
3. Verify repeated calls do not duplicate the alert, then test balance recovery and a subsequent drop.
4. As HR, inspect `/api/leavebalance/alerts` and update thresholds via `/api/leavebalance/alert-thresholds` (including invalid ordering like `Low < Critical`).

## 13. Any Assumptions or Limitations
- Thresholds and per-employee duplicate-suppression state are held in memory in this sprint so no database migration is required; durable persistence can be added in a future sprint if needed.