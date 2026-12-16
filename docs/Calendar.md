# Leave Calendar

## 1. Feature Overview
The Leave Calendar feature provides a role-aware calendar and list view of employee leave schedules across the school, color-coded by leave type and visually distinguishing approved requests from pending requests.

## 2. Feature Purpose
Managers and HR need a clear schedule of who is on leave, when leave starts and ends, and what leave type is involved, while respecting role permissions and hiding cancelled or rejected requests by default.

## 3. How the Feature Works
`LeaveCalendarService` queries `Transactions` overlapping the selected date range (including multi-day leaves that start before the month and end inside it), applies role-based scope restrictions, maps each configured leave type to a color for the legend and calendar events, and returns `LeaveCalendarResponseDto` via `GET /api/dashboard/calendar`.

## 4. Business Rules
- Approved requests appear as normal solid events; pending requests (`Pending` and `Pending HR`) use a distinct dashed border style.
- Cancelled and rejected requests are hidden by default unless explicitly filtered or toggled.
- Requests spanning across month boundaries are included whenever their `[StartDate, EndDate]` range overlaps the active month.
- Authorization is enforced on the backend based on user claims and role, not just in the UI.
- Sensitive medical details or private attachments are never exposed in calendar items.

## 5. User Roles and Permissions
- **Employee**: Sees their own personal leave schedule (`Personal` scope) and cannot query another employee's calendar.
- **Manager**: Sees their team's and own leave schedule (`Department` / team scope).
- **HR / Board**: Sees school-wide leave schedules (`School-Wide` scope).

## 6. Database Changes
No database schema changes or migrations were required. Existing `Transactions`, `TransactionTypes`, `Statuses`, and `Employees` tables and `ILeaveCalculationService` are reused.

## 7. Models and DTOs Added or Modified
- Added `LeaveCalendarItemDto`, `LeaveTypeLegendItemDto`, and `LeaveCalendarResponseDto` in `RMS_BACKEND/DTOs/CalendarDtos.cs`.

## 8. Controllers and Services Added or Modified
- Added `ILeaveCalendarService` and `LeaveCalendarService` in `RMS_BACKEND/Services/LeaveCalendarService.cs`.
- Modified `DashboardController` in `RMS_BACKEND/Controllers/DashboardController.cs` to expose `GET /api/dashboard/calendar`.

## 9. API Endpoints or UI Changes
- **Backend Endpoint**: `GET /api/dashboard/calendar` supporting `startDate`, `endDate`, `employeeId`, `departmentId`, `transactionTypeId`, `statusId`, and `includeCancelledOrRejected`.
- **Frontend Changes**:
  - Added `FrontEnd/src/pages/LeaveCalendar.jsx` with monthly calendar grid, list view toggle, month navigation, dynamic legend, filters, and event details modal.
  - Added `/calendar` route in `FrontEnd/src/App.jsx` and `Leave Calendar` navigation link in `FrontEnd/src/components/Sidebar.jsx`.

## 10. Notification Behavior
No separate push or email notifications are sent by the calendar view.

## 11. Important Edge Cases
- Leave starting in a previous month and ending inside the selected month still renders on the covered days of the active month.
- Cancelling or rejecting a request removes it from the default calendar view.
- An Employee passing another `employeeId` query parameter is denied with `403 Forbidden`.

## 12. Testing Instructions
1. Run `dotnet build` and `dotnet test`.
2. Open `/calendar` as an Employee, Manager, and HR user and verify scope isolation.
3. Navigate between months, test multi-month leave ranges, toggle List vs. Month view, apply filters, and click a leave item to inspect details.

## 13. Any Assumptions or Limitations
- Leave type colors are assigned deterministically from known leave types and a fallback palette without requiring a schema change; if persistent per-type custom colors in the database are desired later, a column can be added in a future sprint.