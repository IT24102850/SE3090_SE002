using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmeBackend.Data;
using SmeBackend.Models;
using SmeBackend.Services;
using SmeBackend.Shared;
using SmeBackend.Authorization;
using SmeBackend.Services.PlatformBilling;
using System.Text.Json;

namespace SmeBackend.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class BookingsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IReminderChannelSender _reminderSender;
    private readonly IPushNotificationSender _pushSender;

    public BookingsController(AppDbContext db, IReminderChannelSender reminderSender, IPushNotificationSender pushSender)
    {
        _db = db;
        _reminderSender = reminderSender;
        _pushSender = pushSender;
    }

    // A customer is one global account with a membership row per business
    // (Services/CustomerAccountService.cs), and each membership makes its
    // own bookings under its own id. "My bookings" and ownership therefore
    // mean the whole account, not just the row the token was minted for.
    // Built on _db rather than injected so the constructor the tests use
    // stays as it is.
    private ICustomerAccountService Customers => new CustomerAccountService(_db);

    /// <summary>
    /// Pay to confirm: prices the booking on the server, holds the seat and
    /// hands off to the tenant's payment gateway.
    /// </summary>
    /// <remarks>
    /// POST /api/bookings/checkout?provider=&amp;method=
    ///
    /// The booking comes back PendingPayment with a hold that expires, plus
    /// whatever the gateway needs the client to do next (a client secret, or
    /// a URL to send the customer to). The booking only becomes Confirmed
    /// when the gateway says the money arrived - never because the client
    /// says so.
    ///
    /// A booking type that takes payment at the venue returns a Confirmed
    /// booking and no checkout, which is how every tenant behaves until it
    /// configures a "payment" block on the type.
    /// </remarks>
    [HttpPost("checkout")]
    [Authorize]
    public async Task<IActionResult> Checkout(
        [FromBody] CreateBookingDto dto,
        [FromServices] Services.BookingPayments.IBookingCheckoutService checkout,
        [FromQuery] string? provider = null,
        [FromQuery] string method = "Card",
        CancellationToken ct = default)
    {
        var actor = Services.Billing.BillingActor.FromPrincipal(User);
        if (actor is null) return Unauthorized();

        var result = await checkout.StartAsync(actor, dto, provider, method, ct);
        return result.Success
            ? Ok(result.Value)
            : StatusCode(result.StatusCode, new { message = result.Error });
    }

    // ── FR-B1: Search availability ─────────────────────────────
    // Consults the resource's weekly ResourceSchedule (falls back to 9am-5pm if
    // the resource has no schedule configured yet) and honors the booking type's
    // buffer time so back-to-back bookings leave the configured gap.
    /// <summary>FR-B1: lists a resource's bookable slots for one day, honoring its weekly schedule and the booking type's buffer time.</summary>
    [HttpGet("available-slots")]
    [AllowAnonymous]
    public async Task<IActionResult> GetAvailableSlots(
        [FromQuery] Guid resourceId,
        [FromQuery] DateTime date,
        [FromQuery] int? duration = null,
        [FromQuery] Guid? bookingTypeId = null,
        [FromQuery] int tz = 0)
    {
        date = DateTimeUtil.AsUtc(date);

        // `tz` is the business's offset east of UTC in minutes on `date`
        // (330 for Sri Lanka), the same convention the report endpoints use.
        // The weekly schedule is local wall-clock time, so without it a boat
        // that sails at 06:00 was offered at 06:00 UTC - 11:30 in Mirissa.
        // Zero (the default) keeps the old behaviour for callers that omit it.
        var utcOffset = TimeSpan.FromMinutes(Math.Clamp(tz, -14 * 60, 14 * 60));
        var dayStartUtc = date.Date - utcOffset;
        var dayEndUtc = dayStartUtc.AddDays(1);

        // This endpoint is AllowAnonymous because the public booking widget
        // lives on the business's own website and has no token. Anonymous
        // requests carry no tenant context, so the global
        // TenantId == CurrentTenantId filter on Resource matches nothing and
        // every lookup came back 404 - which the widget renders as "No times
        // available that day", so the business looks fully booked rather than
        // broken. Filters off, with the soft-delete condition written out by
        // hand, exactly as PublicBookingController already does.
        var resource = await _db.Resources.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == resourceId && r.DeletedAt == null);
        if (resource == null) return NotFound(new { message = "Resource not found." });

        // A suspended business stops taking bookings, so its availability
        // should not be readable either. The Tenant filter is IsActive, so a
        // suspended tenant simply is not found here.
        if (!await _db.Tenants.AsNoTracking().AnyAsync(t => t.Id == resource.TenantId))
            return NotFound(new { message = "Resource not found." });

        var dayOfWeek = (int)date.DayOfWeek;
        var schedule = await _db.ResourceSchedules.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ResourceId == resourceId && s.DayOfWeek == dayOfWeek);

        var bufferBefore = 0;
        var bufferAfter = 0;
        Models.BookingType? bookingType = null;
        if (bookingTypeId.HasValue)
        {
            bookingType = await _db.BookingTypes.AsNoTracking()
                .FirstOrDefaultAsync(bt => bt.Id == bookingTypeId);
            if (bookingType != null)
            {
                bufferBefore = bookingType.BufferMinutesBefore;
                bufferAfter = bookingType.BufferMinutesAfter;
            }
        }

        // An explicit duration wins, otherwise the booking type's own length.
        // The old `int duration = 60` default meant the type's length was
        // never used, so a 4-hour whale-watching sailing was cut into four
        // 1-hour "slots" a guest could book at 07:30 or 09:30.
        var slotMinutes = duration is > 0 ? duration.Value
            : bookingType?.DefaultDurationMinutes is > 0 ? bookingType.DefaultDurationMinutes
            : 60;

        // A shared vessel sells seats, not exclusive use of the day. Null
        // here (the ordinary one-party-at-a-time resource) keeps the
        // original conflict behaviour exactly.
        var capacity = CapacityRules.Resolve(resource, bookingType);

        // WeatherCancelled belongs with the other releases: the sea took the
        // sailing, so its seats go back on sale. Availability.CheckAsync has
        // always excluded it, and leaving it in here was why a called-off
        // trip could still hold a slot shut.
        var existing = await _db.Bookings.AsNoTracking()
            .HoldingSeats(DateTime.UtcNow)
            .Where(b => b.ResourceId == resourceId
                && b.StartTime >= dayStartUtc && b.StartTime < dayEndUtc
                && b.Status != Models.BookingStatus.Rejected)
            .Select(b => new { b.StartTime, b.EndTime, b.TicketBreakdown, b.AttendeeCount })
            .ToListAsync();

        var isClosedException = await _db.ResourceScheduleExceptions.AsNoTracking()
            .AnyAsync(e => e.ResourceId == resourceId && e.Date == date.Date);

        var (isOpen, slots) = SlotCalculator.Calculate(
            date, schedule, slotMinutes, bufferBefore, bufferAfter,
            existing.Select(b => new SlotBooking(
                b.StartTime, b.EndTime, TicketPricing.SeatsUsed(b.TicketBreakdown, b.AttendeeCount))).ToList(),
            DateTime.UtcNow, isClosedException, capacity, utcOffset);

        return Ok(new
        {
            date = date.Date,
            isOpen,
            resourceId,
            capacity,
            slots = slots.Select(s => new
            {
                startTime = s.StartTime,
                endTime = s.EndTime,
                isAvailable = s.IsAvailable,
                capacity = s.Capacity,
                seatsRemaining = s.SeatsRemaining,
            })
        });
    }

    // Night/DateRange/Package booking types (see docs/tourism-business-template.md)
    // don't have fixed-duration "slots" - the customer picks a start/end date
    // range directly, so all the picker needs is which ranges are already
    // taken. Deliberately not reusing GetAvailableSlots/SlotCalculator, which
    // is Slot-specific (fixed-duration sub-day windows within one day's
    // ResourceSchedule) and stays untouched.
    /// <summary>Lists already-booked date ranges for a resource, for Night/DateRange/Package booking types.</summary>
    [HttpGet("unavailable-ranges")]
    [AllowAnonymous]
    public async Task<IActionResult> GetUnavailableRanges(
        [FromQuery] Guid resourceId,
        [FromQuery] DateTime from,
        [FromQuery] DateTime to)
    {
        from = DateTimeUtil.AsUtc(from);
        to = DateTimeUtil.AsUtc(to);

        var resourceExists = await _db.Resources.AnyAsync(r => r.Id == resourceId);
        if (!resourceExists) return NotFound(new { message = "Resource not found." });

        var ranges = await _db.Bookings.AsNoTracking()
            .Where(b => b.ResourceId == resourceId
                && b.DeletedAt == null
                && b.Status != Models.BookingStatus.Cancelled
                && b.Status != Models.BookingStatus.Rejected
                && b.StartTime < to && b.EndTime > from)
            .Select(b => new { b.StartTime, b.EndTime })
            .ToListAsync();

        return Ok(ranges.Select(r => new { startTime = r.StartTime, endTime = r.EndTime }));
    }

    // ── FR-B2: Create booking ─────────────────────────────────
    // Requires auth (FR-C1: no anonymous booking — signing up is the point).
    // A Customer caller can only ever book for themselves: BookedBy is
    // ignored from the payload and forced to the caller's own id. Staff can
    // still book on behalf of a patient via BookedBy/BookedFor.
    /// <summary>FR-B2: creates a booking, after conflict detection and business-rule validation.</summary>
    //
    // The free plan caps bookings per month. The meter is applied here, on
    // the one path every booking goes through, rather than counting rows:
    // a booking that was later cancelled still used the capacity, and a
    // tenant who could delete their way under the cap would not have a cap.
    [HttpPost]
    [MetersPlanQuota(UsageMetrics.Bookings)]
    public async Task<IActionResult> Create([FromBody] CreateBookingDto dto)
    {
        var (callerId, callerRole) = CallerIdentity();
        if (callerId == null) return Unauthorized();

        var startTime = DateTimeUtil.AsUtc(dto.StartTime);
        var endTime = DateTimeUtil.AsUtc(dto.EndTime);

        if (endTime <= startTime)
            return BadRequest(new { message = "EndTime must be after StartTime." });

        // FR-B3: Conflict detection, or - on a shared vehicle such as a
        // whale-watching boat - a capacity check instead, since twenty
        // reservations legitimately share one sailing.
        var seats = TicketPricing.SeatsUsed(
            dto.TicketBreakdown == null ? null : TicketPricing.Serialize(dto.TicketBreakdown),
            dto.AttendeeCount);

        // Attach the booking to the departure it is actually on.
        //
        // Departures were added after the booking flow existed, so every
        // client that predates them - the customer app, the admin booking
        // form, the bulk and recurring paths - sends no DepartureId, and
        // those bookings then never appear on the departure board even
        // though they are real reservations on a real sailing. Resolving it
        // here fixes every one of those callers at once, and it runs before
        // the capacity check so the seats count against the right sailing.
        //
        // Matched on an exact start time for that vessel: a booking at 09:00
        // is genuinely not the 06:30 sailing, and quietly folding it into one
        // would put guests on a manifest they never booked. No departure at
        // that moment leaves the link null and behaves exactly as before.
        var departureId = dto.DepartureId ?? await _db.Departures.AsNoTracking()
            .Where(d => d.ResourceId == dto.ResourceId && d.ScheduledDeparture == startTime)
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync();

        var availability = await CheckAvailabilityAsync(
            dto.ResourceId, dto.BookingTypeId, departureId, startTime, endTime, seats);
        if (availability.Error != null)
            return availability.IsCapacityFailure
                ? BadRequest(new { message = availability.Error, capacity = availability.Capacity, seatsRemaining = availability.SeatsRemaining })
                : Conflict(new { message = availability.Error });

        var businessRuleError = await ValidateBusinessRulesAsync(dto.ResourceId, startTime, endTime, dto.BookingTypeId);
        if (businessRuleError != null)
            return BadRequest(new { message = businessRuleError });

        var bookedBy = callerRole == Roles.Customer ? callerId.Value : dto.BookedBy;

        // Per-ticket-type pricing (2 adults + 1 child in one reservation).
        // Absent a breakdown this is all null and the booking behaves
        // exactly as it did before ticket breakdowns existed.
        var bookingType = await _db.BookingTypes.AsNoTracking()
            .FirstOrDefaultAsync(bt => bt.Id == dto.BookingTypeId);
        var priced = dto.TicketBreakdown is { Count: > 0 }
            ? TicketPricing.Price(dto.TicketBreakdown, bookingType, startTime)
            : null;

        var booking = new Booking
        {
            TenantId = dto.TenantId,
            ResourceId = dto.ResourceId,
            BookingTypeId = dto.BookingTypeId,
            BookedBy = bookedBy,
            BookedFor = dto.BookedFor,
            Title = dto.Title,
            Notes = dto.Notes,
            StartTime = startTime,
            EndTime = endTime,
            Status = Models.BookingStatus.Pending,
            Priority = dto.Priority,
            AttendeeCount = dto.AttendeeCount ?? (priced?.TotalQuantity > 0 ? priced.TotalQuantity : null),
            FormData = dto.FormData,
            DepartureId = departureId,
            TicketBreakdown = priced != null ? TicketPricing.Serialize(priced.Lines) : null,
            Waiver = dto.Waiver,
            Source = dto.Source,
            TotalCost = priced?.Total
        };

        await BookingExclusivity.ApplyAsync(_db, booking);
        _db.Bookings.Add(booking);

        var resourceName = (await _db.Resources.FindAsync(dto.ResourceId))?.Name;
        // A new booking is Pending, so saying "confirmed" here contradicts
        // the status the guest sees on the same screen - and contradicts the
        // BookingConfirmed notification that a member of staff sends later.
        var confirmationTitle = bookingType?.RequiresApproval == true ? "Booking requested" : "Booking received";
        var confirmationMessage = bookingType?.RequiresApproval == true
            ? $"Your request for {resourceName} on {startTime:MMM d, h:mm tt} is with the business for approval."
            : $"Your booking for {resourceName} on {startTime:MMM d, h:mm tt} is in - we'll confirm it shortly.";
        NotificationHelper.Queue(_db, dto.TenantId, bookedBy, "BookingConfirmation",
            confirmationTitle, confirmationMessage);
        NotifyDesk(dto.TenantId, "BookingCreated", "New booking",
            $"{await GuestNameAsync(dto.BookedFor, bookedBy)} booked {resourceName} for {startTime:MMM d, h:mm tt}.");

        // If this resource sells materialised slots (spec 2.3), take the
        // ones this booking covers. A resource with none is unaffected.
        await AvailabilitySlotService.MarkBookedAsync(_db, booking);

        await _db.SaveChangesAsync();
        await _pushSender.SendAsync(dto.TenantId, bookedBy, confirmationTitle, confirmationMessage);

        return CreatedAtAction(nameof(GetById), new { id = booking.Id }, new
        {
            booking.Id,
            booking.StartTime,
            booking.EndTime,
            booking.Status,
            ResourceName = resourceName,
            booking.DepartureId,
            booking.TicketBreakdown,
            booking.TotalCost,
            Currency = priced?.Currency,
            SeasonLabel = priced?.SeasonLabel,
            IsOffPeakRate = priced?.IsOffPeak ?? false,
            // Non-blocking: the sale went through, the board should show
            // this sailing as nearly full (the 90% threshold in section 3.1).
            CapacityWarning = availability.Warning
        });
    }

    // ── FR-B5: Reschedule ─────────────────────────────────────
    /// <summary>FR-B5: moves a booking to a new time, subject to the cutoff window, conflict detection, and business rules.</summary>
    [HttpPut("{id}/reschedule")]
    public async Task<IActionResult> Reschedule(Guid id, [FromBody] RescheduleDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        var ownership = await CheckOwnershipAsync(booking);
        if (ownership != null) return ownership;

        var newStart = DateTimeUtil.AsUtc(dto.NewStartTime);
        var newEnd = DateTimeUtil.AsUtc(dto.NewEndTime);
        if (newEnd <= newStart)
            return BadRequest(new { message = "NewEndTime must be after NewStartTime." });

        var tenant = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == booking.TenantId);
        var cutoff = booking.StartTime.AddHours(-(tenant?.RescheduleCutoffHours ?? 2));
        if (DateTime.UtcNow > cutoff)
            return BadRequest(new { message = $"Cannot reschedule within {tenant?.RescheduleCutoffHours ?? 2} hour(s) of the appointment." });

        var seats = TicketPricing.SeatsUsed(booking.TicketBreakdown, booking.AttendeeCount);
        var availability = await CheckAvailabilityAsync(
            booking.ResourceId, booking.BookingTypeId, booking.DepartureId, newStart, newEnd, seats, excludeBookingId: id);
        if (availability.Error != null)
            return availability.IsCapacityFailure
                ? BadRequest(new { message = availability.Error, capacity = availability.Capacity, seatsRemaining = availability.SeatsRemaining })
                : Conflict(new { message = "New slot conflicts with existing booking." });

        var businessRuleError = await ValidateBusinessRulesAsync(booking.ResourceId, newStart, newEnd, booking.BookingTypeId, excludeBookingId: id);
        if (businessRuleError != null)
            return BadRequest(new { message = businessRuleError });

        booking.StartTime = newStart;
        booking.EndTime = newEnd;
        booking.UpdatedAt = DateTime.UtcNow;

        // Moving a booking frees where it was and takes where it went.
        await AvailabilitySlotService.ReleaseAsync(_db, booking.Id);
        await AvailabilitySlotService.MarkBookedAsync(_db, booking);

        var rescheduleMessage = $"Your booking was moved to {newStart:MMM d, h:mm tt}.";
        NotificationHelper.Queue(_db, booking.TenantId, booking.BookedBy, "BookingRescheduled",
            "Booking rescheduled", rescheduleMessage);
        NotifyDesk(booking.TenantId, "BookingRescheduled", "Booking moved",
            $"{await GuestNameAsync(booking.BookedFor, booking.BookedBy)} was moved to {newStart:MMM d, h:mm tt}.");

        await _db.SaveChangesAsync();
        await _pushSender.SendAsync(booking.TenantId, booking.BookedBy, "Booking rescheduled", rescheduleMessage);
        return Ok(booking);
    }

    // ── FR-B5: Cancel ─────────────────────────────────────────
    /// <summary>FR-B5: cancels a booking, subject to the cancellation cutoff window.</summary>
    [HttpPut("{id}/cancel")]
    public async Task<IActionResult> Cancel(Guid id)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        var ownership = await CheckOwnershipAsync(booking);
        if (ownership != null) return ownership;

        var tenant = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == booking.TenantId);
        var cutoff = booking.StartTime.AddHours(-(tenant?.CancellationCutoffHours ?? 1));
        if (DateTime.UtcNow > cutoff)
            return BadRequest(new { message = $"Cannot cancel within {tenant?.CancellationCutoffHours ?? 1} hour(s) of the appointment." });

        booking.Status = Models.BookingStatus.Cancelled;
        booking.UpdatedAt = DateTime.UtcNow;

        var cancelMessage = $"Your booking for {booking.StartTime:MMM d, h:mm tt} was cancelled.";
        NotificationHelper.Queue(_db, booking.TenantId, booking.BookedBy, "BookingCancelled",
            "Booking cancelled", cancelMessage);
        // The slots go back on sale the moment the booking is off.
        await AvailabilitySlotService.ReleaseAsync(_db, booking.Id);

        NotifyDesk(booking.TenantId, "BookingCancelled", "Booking cancelled",
            $"{await GuestNameAsync(booking.BookedFor, booking.BookedBy)} cancelled the {booking.StartTime:MMM d, h:mm tt} slot.");

        await _db.SaveChangesAsync();
        await _pushSender.SendAsync(booking.TenantId, booking.BookedBy, "Booking cancelled", cancelMessage);
        return Ok(new { message = "Booking cancelled." });
    }

    // The desk's own copy of a booking update. The customer's notification is
    // addressed to them personally, so without this the workspace bell above
    // the dashboard stays empty while bookings are made, moved and dropped.
    // UserId == null is the tenant-wide row NotificationsController surfaces
    // to Admin/Manager.
    private void NotifyDesk(Guid tenantId, string type, string title, string message) =>
        NotificationHelper.Queue(_db, tenantId, null, type, title, message);

    // Whose booking it is, for the desk's copy: the person it was booked for,
    // else whoever made it.
    private async Task<string> GuestNameAsync(Guid? bookedFor, Guid bookedBy) =>
        await _db.Users.AsNoTracking()
            .Where(u => u.Id == (bookedFor ?? bookedBy))
            .Select(u => u.FullName)
            .FirstOrDefaultAsync() ?? "A guest";

    // Resolves the caller's id/role from the JWT. Returns (null, null) when unauthenticated.
    private (Guid? Id, string? Role) CallerIdentity()
    {
        var idClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var role = User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
        return (Guid.TryParse(idClaim, out var id) ? id : (Guid?)null, role);
    }

    // A booking can only be read/changed by the patient who made it, or by
    // Staff/Manager/Admin (front-desk / clinical staff). Returns an
    // ActionResult to short-circuit on failure, or null to proceed.
    private async Task<IActionResult?> CheckOwnershipAsync(Booking booking)
    {
        var (callerId, callerRole) = CallerIdentity();
        if (callerId == null) return Unauthorized();
        if (callerRole is Roles.Admin or Roles.Manager or Roles.Staff) return null;
        if (booking.BookedBy == callerId) return null;
        // Booked under another membership of the same customer account.
        if (callerRole == Roles.Customer && (await Customers.AccountIdsAsync(callerId.Value)).Contains(booking.BookedBy)) return null;
        return Forbid();
    }

    // Shared by Create, Reschedule and RouteOrCreateBatchAsync — was
    // duplicated 3x with a slightly different Rejected-status behavior in
    // each; excludeRejected preserves that (RouteOrCreateBatchAsync's bulk
    // path already excluded Rejected bookings from conflicting; Create and
    // Reschedule never did) rather than silently changing either.
    // Both rules live in Shared/Availability so the public website widget
    // books against exactly the same conflict and capacity checks.
    private Task<bool> HasConflictAsync(
        Guid resourceId, DateTime start, DateTime end, Guid? excludeBookingId = null, bool excludeRejected = false) =>
        Availability.HasConflictAsync(_db, resourceId, start, end, excludeBookingId, excludeRejected);

    private Task<AvailabilityOutcome> CheckAvailabilityAsync(
        Guid resourceId, Guid bookingTypeId, Guid? departureId,
        DateTime start, DateTime end, int seats, Guid? excludeBookingId = null) =>
        Availability.CheckAsync(_db, resourceId, bookingTypeId, departureId, start, end, seats, excludeBookingId);

    // Enforces per-resource lunch-break gaps and a max-hours/day cap, both
    // configured on ResourceSchedule (ResourcesController's schedule
    // editor). Independent of HasConflictAsync above — a booking can pass
    // conflict detection (no overlap with another booking) yet still
    // violate a business rule, e.g. it falls inside the lunch break, or the
    // resource is already fully booked for the day even with gaps between
    // bookings.
    // Only meaningful for Slot bookings (fixed-duration, sub-day). A
    // Night/DateRange/Package booking spans multiple calendar days by
    // design — "8 hours/day" and "lunch break" aren't concepts that apply
    // to a multi-day reservation, so those units skip this check entirely
    // rather than being measured against a single day's cap.
    private async Task<string?> ValidateBusinessRulesAsync(
        Guid resourceId, DateTime start, DateTime end, Guid bookingTypeId, Guid? excludeBookingId = null)
    {
        var bookingUnit = await _db.BookingTypes.AsNoTracking()
            .Where(bt => bt.Id == bookingTypeId)
            .Select(bt => bt.BookingUnit)
            .FirstOrDefaultAsync();
        if (bookingUnit != null && bookingUnit != "Slot")
            return null;

        var dayOfWeek = (int)start.DayOfWeek;
        var schedule = await _db.ResourceSchedules.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ResourceId == resourceId && s.DayOfWeek == dayOfWeek);

        if (schedule?.LunchBreakStart != null && schedule.LunchBreakEnd != null)
        {
            var breakStart = start.Date.Add(schedule.LunchBreakStart.Value);
            var breakEnd = start.Date.Add(schedule.LunchBreakEnd.Value);
            if (start < breakEnd && end > breakStart)
                return $"This time falls within the resource's lunch break ({schedule.LunchBreakStart:hh\\:mm}-{schedule.LunchBreakEnd:hh\\:mm}).";
        }

        var maxHours = schedule?.MaxDailyBookedHours ?? 8m;
        var existingBookingsToday = await _db.Bookings.AsNoTracking()
            .Where(b => b.ResourceId == resourceId
                && b.DeletedAt == null
                && b.Status != Models.BookingStatus.Cancelled
                && b.Status != Models.BookingStatus.WeatherCancelled
                && b.Status != Models.BookingStatus.Rejected
                && b.StartTime.Date == start.Date
                && (excludeBookingId == null || b.Id != excludeBookingId))
            .Select(b => new { b.StartTime, b.EndTime })
            .ToListAsync();

        // The cap is on how long the *resource* is in use, so overlapping
        // bookings are merged rather than added up. On an exclusive resource
        // nothing overlaps (conflict detection saw to that) and this is
        // arithmetically identical to the sum it replaces; on a shared
        // vessel it is the difference between "one 4-hour sailing" and
        // "80 hours", which is what twenty guests on one boat used to
        // measure as.
        var windows = existingBookingsToday
            .Select(b => (b.StartTime, b.EndTime))
            .Append((start, end))
            .OrderBy(w => w.Item1)
            .ToList();

        var bookedMinutes = 0d;
        var (mergedStart, mergedEnd) = windows[0];
        foreach (var (windowStart, windowEnd) in windows.Skip(1))
        {
            if (windowStart <= mergedEnd)
            {
                if (windowEnd > mergedEnd) mergedEnd = windowEnd;
                continue;
            }
            bookedMinutes += (mergedEnd - mergedStart).TotalMinutes;
            (mergedStart, mergedEnd) = (windowStart, windowEnd);
        }
        bookedMinutes += (mergedEnd - mergedStart).TotalMinutes;

        var totalHours = (decimal)bookedMinutes / 60m;

        if (totalHours > maxHours)
            return $"This resource is limited to {maxHours} booked hour(s) per day; this booking would bring the total to {totalHours:0.#} hour(s).";

        return null;
    }

    // ── FR-B7: QR Check-in (simplified - uses Booking ID) ─────
    /// <summary>FR-B7: checks a booking in when staff scans its QR code (the raw booking ID).</summary>
    [HttpPost("{id}/checkin")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> CheckIn(Guid id)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();
        booking.Status = Models.BookingStatus.CheckedIn;
        booking.CheckInAt = DateTime.UtcNow;
        booking.UpdatedAt = DateTime.UtcNow;
        // A restaurant order checked in from the QR scanner is in the
        // kitchen too, so its recipe (if any) comes off stock the same way.
        await RecipeConsumptionService.ApplyAsync(_db, booking);
        NotificationHelper.Queue(_db, booking.TenantId, booking.BookedBy, "BookingCheckedIn",
            "Checked in", $"You're checked in for your {booking.StartTime:MMM d, h:mm tt} booking.");
        await _db.SaveChangesAsync();

        return Ok(new { message = "Patient checked in.", booking.Status });
    }
    

    // ── Liability waiver (section 3.6) ───────────────────────
    // Kept off UpdateBooking on purpose: a waiver is signed by the guest, so
    // the customer-facing app must be able to record one without also being
    // handed the Admin/Manager/Staff-only booking editor.
    /// <summary>Records that a guest signed the liability waiver for a booking.</summary>
    [HttpPut("{id}/waiver")]
    public async Task<IActionResult> SetWaiver(Guid id, [FromBody] SetWaiverDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        var ownership = await CheckOwnershipAsync(booking);
        if (ownership != null) return ownership;

        if (string.IsNullOrWhiteSpace(dto.SignerName))
            return BadRequest(new { message = "SignerName is required to record a waiver." });

        booking.Waiver = JsonSerializer.Serialize(new
        {
            signedAt = dto.SignedAt.HasValue ? DateTimeUtil.AsUtc(dto.SignedAt.Value) : DateTime.UtcNow,
            signerName = dto.SignerName,
            minorCount = dto.MinorCount ?? 0,
        });
        booking.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(new { booking.Id, booking.Waiver });
    }

    /// <summary>Replaces a booking's ticket breakdown and re-prices it (e.g. a child added to an existing reservation).</summary>
    [HttpPut("{id}/tickets")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> SetTickets(Guid id, [FromBody] SetTicketsDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        if (dto.TicketBreakdown.Count == 0)
            return BadRequest(new { message = "At least one ticket line is required." });

        var seats = dto.TicketBreakdown.Sum(t => t.Qty);
        var availability = await CheckAvailabilityAsync(
            booking.ResourceId, booking.BookingTypeId, booking.DepartureId,
            booking.StartTime, booking.EndTime, seats, excludeBookingId: id);
        if (availability.Error != null && availability.IsCapacityFailure)
            return BadRequest(new { message = availability.Error, capacity = availability.Capacity, seatsRemaining = availability.SeatsRemaining });

        var bookingType = await _db.BookingTypes.AsNoTracking()
            .FirstOrDefaultAsync(bt => bt.Id == booking.BookingTypeId);
        var priced = TicketPricing.Price(dto.TicketBreakdown, bookingType, booking.StartTime);

        booking.TicketBreakdown = TicketPricing.Serialize(priced.Lines);
        booking.AttendeeCount = priced.TotalQuantity;
        booking.TotalCost = priced.Total;
        booking.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(new
        {
            booking.Id,
            booking.TicketBreakdown,
            booking.TotalCost,
            priced.Currency,
            priced.SeasonLabel,
            IsOffPeakRate = priced.IsOffPeak,
            CapacityWarning = availability.Warning,
        });
    }

    /// <summary>Prices a ticket breakdown without creating anything, so the booking form can show a live total.</summary>
    [HttpPost("quote")]
    public async Task<IActionResult> Quote([FromBody] QuoteDto dto)
    {
        var bookingType = await _db.BookingTypes.AsNoTracking()
            .FirstOrDefaultAsync(bt => bt.Id == dto.BookingTypeId);
        if (bookingType == null) return NotFound(new { message = "Booking type not found." });

        var on = DateTimeUtil.AsUtc(dto.StartTime == default ? DateTime.UtcNow : dto.StartTime);
        var priced = TicketPricing.Price(dto.TicketBreakdown ?? new List<TicketLine>(), bookingType, on);
        var config = JsonAttributes.Root(bookingType.ConfigJson);

        return Ok(new
        {
            lines = priced.Lines,
            totalQuantity = priced.TotalQuantity,
            total = priced.Total,
            priced.Currency,
            priced.SeasonLabel,
            isOffPeakRate = priced.IsOffPeak,
            // Seasonality hints (section 3.8) - null when the operator has
            // not declared a season, which is not the same as out of season.
            inSeason = TicketPricing.IsInSeason(config, on),
            weatherDependent = JsonAttributes.Bool(config, "season.weatherDependent"),
        });
    }

    // ── Equipment reservation (cross-component link to Equipment) ─────
    // See EquipmentController.cs. Distinct from the Inventory module.
    /// <summary>Reserves equipment against a booking, decrementing stock.</summary>
    [HttpPost("{id}/equipment")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> ReserveEquipment(Guid id, [FromBody] ReserveEquipmentDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        var item = await _db.EquipmentItems.FirstOrDefaultAsync(i => i.Id == dto.EquipmentItemId);
        if (item == null) return NotFound(new { message = "Equipment item not found." });
        if (item.CurrentStock < dto.Quantity)
            return BadRequest(new { message = $"Only {item.CurrentStock} {item.Unit} of {item.Name} in stock." });

        item.CurrentStock -= dto.Quantity;
        var reservation = new EquipmentReservation
        {
            TenantId = booking.TenantId,
            BookingId = id,
            EquipmentItemId = dto.EquipmentItemId,
            Quantity = dto.Quantity
        };
        _db.EquipmentReservations.Add(reservation);
        await _db.SaveChangesAsync();

        return Ok(new { reservation.Id, item.Name, reservation.Quantity, RemainingStock = item.CurrentStock });
    }

    /// <summary>Releases a previously reserved equipment item, restoring its stock.</summary>
    [HttpDelete("{id}/equipment/{reservationId}")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> ReleaseEquipment(Guid id, Guid reservationId)
    {
        var reservation = await _db.EquipmentReservations
            .FirstOrDefaultAsync(r => r.Id == reservationId && r.BookingId == id);
        if (reservation == null) return NotFound();

        var item = await _db.EquipmentItems.FindAsync(reservation.EquipmentItemId);
        if (item != null) item.CurrentStock += reservation.Quantity;

        _db.EquipmentReservations.Remove(reservation);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ── FR-B8: Update status ───────────────────────────────────
    /// <summary>FR-B8: sets a booking's status (e.g. staff marking it InProgress/Completed/NoShow).</summary>
    [HttpPut("{id}/status")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] UpdateStatusDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        var now = DateTime.UtcNow;
        booking.Status = dto.Status;
        // Stamp the flow milestones the clinic dashboard measures wait and
        // visit time from. Only the first transition into each stage sets
        // its timestamp, so re-saving a status never rewrites history.
        // The restaurant board reads the same three stamps as "in kitchen",
        // "ready" and "served/delivered".
        switch (dto.Status)
        {
            case Models.BookingStatus.CheckedIn:
                booking.CheckInAt ??= now;
                // Ingredients leave the store when the kitchen starts, so a
                // menu type with a recipe decrements stock here (idempotent).
                await RecipeConsumptionService.ApplyAsync(_db, booking);
                break;
            case Models.BookingStatus.InProgress:
                booking.CheckInAt ??= now;
                booking.ConsultationStartedAt ??= now;
                await RecipeConsumptionService.ApplyAsync(_db, booking);
                break;
            case Models.BookingStatus.Completed:
                booking.CheckOutAt ??= now;
                break;
        }
        booking.UpdatedAt = now;

        // The guest only learns of a status change if we tell them, and the
        // five below are the ones that change what they should do next.
        var statusNews = dto.Status switch
        {
            Models.BookingStatus.Confirmed => ("Booking confirmed", $"Your {booking.StartTime:MMM d, h:mm tt} booking is confirmed."),
            Models.BookingStatus.Rejected => ("Booking declined", $"Your {booking.StartTime:MMM d, h:mm tt} request could not be accepted."),
            Models.BookingStatus.Cancelled => ("Booking cancelled", $"Your {booking.StartTime:MMM d, h:mm tt} booking was cancelled."),
            Models.BookingStatus.Completed => ("Visit complete", $"Thanks for coming in on {booking.StartTime:MMM d}."),
            Models.BookingStatus.NoShow => ("Marked as a no-show", $"You were marked absent for {booking.StartTime:MMM d, h:mm tt}."),
            _ => default
        };
        if (statusNews != default)
            NotificationHelper.Queue(_db, booking.TenantId, booking.BookedBy,
                $"Booking{dto.Status}", statusNews.Item1, statusNews.Item2);

        await _db.SaveChangesAsync();
        return Ok(booking);
    }

    // ── FR-B8: Doctor's schedule ──────────────────────────────
    /// <summary>FR-B8: returns the caller's own schedule (bookings on the resource(s) linked to their login).</summary>
    [HttpGet("my-schedule")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> GetMySchedule([FromQuery] DateTime? date)
    {
        var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (userIdClaim == null || !Guid.TryParse(userIdClaim, out var userId)) return Unauthorized();

        // Filtered to the resource(s) linked to this login (FR-B8) — previously
        // this ignored userId entirely and returned every tenant booking.
        var query = _db.Bookings.AsNoTracking()
            .Include(b => b.Resource)
            .Include(b => b.BookingType)
            .Where(b => b.DeletedAt == null
                && b.Status != Models.BookingStatus.Cancelled
                && b.Resource.LinkedUserId == userId)
            .AsQueryable();

        if (date.HasValue)
        {
            var day = DateTimeUtil.AsUtc(date.Value).Date;
            query = query.Where(b => b.StartTime.Date == day);
        }

        var bookings = await query
            .OrderBy(b => b.StartTime)
            .Select(b => new
            {
                b.Id,
                b.TenantId,
                TenantBusinessType = _db.Tenants
                    .Where(t => t.Id == b.TenantId)
                    .Select(t => t.BusinessType)
                    .FirstOrDefault(),
                b.ResourceId,
                ResourceName = b.Resource.Name,
                b.BookingTypeId,
                BookingTypeName = b.BookingType.Name,
                ColorHex = b.BookingType.ColorHex,
                BookingUnit = b.BookingType.BookingUnit,
                b.BookedBy,
                b.BookedFor,
                CustomerName = _db.Users
                    .Where(u => u.Id == (b.BookedFor ?? b.BookedBy))
                    .Select(u => u.FullName)
                    .FirstOrDefault(),
                b.Title,
                b.Notes,
                b.StartTime,
                b.EndTime,
                Status = b.Status.ToString(),
                Priority = b.Priority.ToString(),
                b.AttendeeCount,
                b.TotalCost,
                b.CheckInAt,
                b.ConsultationStartedAt,
                b.CheckOutAt,
                b.DepartureId,
                b.TicketBreakdown,
                b.Waiver,
                b.Source,
                b.CreatedAt
            })
            .ToListAsync();

        return Ok(bookings);
    }

    // ── Existing CRUD ───────────────────────────────────────────
    /// <summary>Reports no-show/completion/cancellation counts and rates for a tenant over a date range.</summary>
    [HttpGet("reports/no-shows")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> GetNoShowStats([FromQuery] Guid tenantId, [FromQuery] DateTime from, [FromQuery] DateTime to)
    {
        from = DateTimeUtil.AsUtc(from);
        to = DateTimeUtil.AsUtc(to);

        var bookings = await _db.Bookings
            .Where(b => b.TenantId == tenantId && b.StartTime >= from && b.StartTime <= to && b.DeletedAt == null)
            .ToListAsync();

        var total = bookings.Count;
        var noShows = bookings.Count(b => b.Status == Models.BookingStatus.NoShow);
        var completed = bookings.Count(b => b.Status == Models.BookingStatus.Completed);
        var cancelled = bookings.Count(b => b.Status == Models.BookingStatus.Cancelled);

        return Ok(new
        {
            total,
            noShows,
            completed,
            cancelled,
            noShowRate = total > 0 ? (noShows / (double)total * 100) : 0,
            utilizationRate = total > 0 ? (completed / (double)total * 100) : 0
        });
    }

    // ── Recurring series (spec 2.3: RecurringPatterns) ──────────
    //
    // The pattern row has always been written when a series is created, but
    // nothing could read it back, so a weekly class was twelve unrelated
    // bookings the moment it was made. These two endpoints make a series a
    // thing you can look at and call off.

    /// <summary>Every recurring series this tenant runs, newest first.</summary>
    [HttpGet("series")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> GetAllSeries([FromQuery] Guid tenantId, CancellationToken ct)
    {
        var patterns = await _db.RecurringPatterns.AsNoTracking()
            .OrderByDescending(p => p.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        if (patterns.Count == 0) return Ok(new { items = Array.Empty<object>() });

        var anchorIds = patterns.Where(p => p.BookingId != null).Select(p => p.BookingId!.Value).ToList();
        var anchors = await _db.Bookings.AsNoTracking()
            .Where(b => anchorIds.Contains(b.Id) && b.TenantId == tenantId)
            .Include(b => b.Resource)
            .Include(b => b.BookingType)
            .ToListAsync(ct);
        var anchorById = anchors.ToDictionary(b => b.Id);

        var now = DateTime.UtcNow;
        var items = new List<object>();

        foreach (var pattern in patterns)
        {
            if (pattern.BookingId == null || !anchorById.TryGetValue(pattern.BookingId.Value, out var anchor)) continue;

            // Occurrences share the anchor's resource, type, customer and
            // time of day — the same shape GetSeries resolves by.
            var timeOfDay = anchor.StartTime.TimeOfDay;
            var siblings = await _db.Bookings.AsNoTracking()
                .Where(b => b.ResourceId == anchor.ResourceId
                    && b.BookingTypeId == anchor.BookingTypeId
                    && b.BookedBy == anchor.BookedBy
                    && b.DeletedAt == null
                    && b.StartTime >= anchor.StartTime
                    && b.StartTime <= pattern.EndDate.AddDays(1))
                .Select(b => new { b.StartTime, b.Status })
                .ToListAsync(ct);
            var mine = siblings.Where(s => s.StartTime.TimeOfDay == timeOfDay).ToList();

            items.Add(new
            {
                patternId = pattern.Id,
                anchorBookingId = anchor.Id,
                title = anchor.Title,
                resourceName = anchor.Resource?.Name,
                bookingTypeName = anchor.BookingType?.Name,
                colorHex = anchor.BookingType?.ColorHex,
                pattern.Frequency,
                pattern.DaysOfWeek,
                pattern.EndDate,
                startTime = anchor.StartTime,
                total = mine.Count,
                remaining = mine.Count(s => s.StartTime > now
                    && s.Status != BookingStatus.Cancelled && s.Status != BookingStatus.Rejected),
                cancelled = mine.Count(s => s.Status == BookingStatus.Cancelled || s.Status == BookingStatus.Rejected),
                // A series whose end date has passed is history, not a live
                // commitment, and the page sorts on that.
                isActive = pattern.EndDate > now,
            });
        }

        return Ok(new { items });
    }

    /// <summary>The recurring pattern behind a booking, with every occurrence in the series.</summary>
    /// <summary>
    /// Every booking that a resource going out of service would strand.
    ///
    /// Read-only, and the only new data the Disruption Recovery Copilot
    /// needs: it is the agent's view of "who is affected", built from the
    /// caller's own permissions. Deposit and attendee counts come back
    /// because the recovery policy ranks by them.
    /// </summary>
    /// <response code="200">The affected bookings, earliest first.</response>
    [HttpGet("affected")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    [ProducesResponseType(typeof(IReadOnlyList<AffectedBookingResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAffected(
        [FromQuery] Guid resourceId,
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        CancellationToken ct)
    {
        if (to <= from) return BadRequest(new { message = "'to' must be after 'from'." });

        var window = (to - from).TotalDays;
        if (window > 90) return BadRequest(new { message = "Look at most 90 days ahead." });

        var fromUtc = DateTimeUtil.AsUtc(from);
        var toUtc = DateTimeUtil.AsUtc(to);

        var bookings = await _db.Bookings.AsNoTracking()
            .HoldingSeats(DateTime.UtcNow)
            .Where(b => b.ResourceId == resourceId
                        && b.Status != BookingStatus.Rejected
                        && b.StartTime < toUtc
                        && b.EndTime > fromUtc)
            .OrderBy(b => b.StartTime)
            .Take(200)
            .Select(b => new
            {
                b.Id, b.BookedBy, b.BookingTypeId, b.StartTime, b.EndTime,
                b.Status, b.AttendeeCount, b.DepositAmount, b.TotalCost,
            })
            .ToListAsync(ct);

        var customerIds = bookings.Select(b => b.BookedBy).Distinct().ToList();
        var customers = await _db.Users.AsNoTracking().IgnoreQueryFilters()
            .Where(u => customerIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var typeIds = bookings.Select(b => b.BookingTypeId).Distinct().ToList();
        var types = await _db.BookingTypes.AsNoTracking()
            .Where(t => typeIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name, ct);

        return Ok(bookings.Select(b => new AffectedBookingResponse(
            b.Id,
            customers.TryGetValue(b.BookedBy, out var name) ? name : "Customer",
            b.BookedBy,
            b.BookingTypeId,
            types.TryGetValue(b.BookingTypeId, out var typeName) ? typeName : "Booking",
            b.StartTime,
            b.EndTime,
            b.Status.ToString(),
            b.AttendeeCount ?? 1,
            b.DepositAmount is > 0,
            b.TotalCost ?? 0m)).ToList());
    }

    /// <summary>
    /// The booking's timeline: every status change, reschedule and resource
    /// move, with who did it and when (Section 5's "history").
    ///
    /// Same visibility rule as the booking itself - staff see any booking in
    /// their tenant, a customer only their own. Resource ids are resolved to
    /// names so the timeline reads as a sentence rather than a pair of GUIDs.
    /// </summary>
    /// <response code="200">The timeline, oldest first.</response>
    /// <response code="404">No such booking in this tenant.</response>
    [HttpGet("{id:guid}/history")]
    [ProducesResponseType(typeof(IReadOnlyList<BookingEventResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetHistory(Guid id, CancellationToken ct)
    {
        var booking = await _db.Bookings.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(b => b.Id == id, ct);
        if (booking == null) return NotFound();

        var ownership = await CheckOwnershipAsync(booking);
        if (ownership != null) return ownership;

        var events = await _db.BookingEvents.AsNoTracking()
            .Where(e => e.BookingId == id)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync(ct);

        var actorIds = events.Where(e => e.ActorUserId.HasValue).Select(e => e.ActorUserId!.Value).Distinct().ToList();
        var actors = await _db.Users.AsNoTracking().IgnoreQueryFilters()
            .Where(u => actorIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        var resourceIds = events
            .Where(e => e.Type == "ResourceChanged")
            .SelectMany(e => new[] { e.FromValue, e.ToValue })
            .Where(v => Guid.TryParse(v, out _))
            .Select(Guid.Parse!).Distinct().ToList();
        var resources = resourceIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Resources.AsNoTracking().IgnoreQueryFilters()
                .Where(r => resourceIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name, ct);

        string? Display(string? value) =>
            value is not null && Guid.TryParse(value, out var guid) && resources.TryGetValue(guid, out var name)
                ? name
                : value;

        return Ok(events.Select(e => new BookingEventResponse(
            e.Id, e.Type,
            e.Type == "ResourceChanged" ? Display(e.FromValue) : e.FromValue,
            e.Type == "ResourceChanged" ? Display(e.ToValue) : e.ToValue,
            e.ActorUserId,
            e.ActorUserId.HasValue && actors.TryGetValue(e.ActorUserId.Value, out var who) ? who : null,
            e.ActorRole, e.Reason, e.CreatedAt)).ToList());
    }

    [HttpGet("{id:guid}/series")]
    public async Task<IActionResult> GetSeries(Guid id, CancellationToken ct)
    {
        var booking = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.DeletedAt == null, ct);
        if (booking == null) return NotFound();

        var ownership = await CheckOwnershipAsync(booking);
        if (ownership != null) return ownership;

        // The pattern is stored against the first occurrence, so a booking
        // anywhere in the series has to find it by the series' shape rather
        // than by its own id.
        var pattern = await _db.RecurringPatterns.AsNoTracking()
            .Where(p => p.BookingId == id)
            .FirstOrDefaultAsync(ct);

        if (pattern == null)
        {
            var siblingIds = await _db.Bookings.AsNoTracking()
                .Where(b => b.ResourceId == booking.ResourceId
                    && b.BookingTypeId == booking.BookingTypeId
                    && b.BookedBy == booking.BookedBy
                    && b.DeletedAt == null)
                .Select(b => b.Id)
                .ToListAsync(ct);
            pattern = await _db.RecurringPatterns.AsNoTracking()
                .Where(p => p.BookingId != null && siblingIds.Contains(p.BookingId.Value))
                .FirstOrDefaultAsync(ct);
        }

        if (pattern == null)
            return Ok(new { isRecurring = false, bookingId = id });

        var anchor = await _db.Bookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == pattern.BookingId, ct);
        if (anchor == null) return Ok(new { isRecurring = false, bookingId = id });

        // Occurrences are the bookings the series produced: same resource,
        // type and customer, same time of day, up to the pattern's end.
        var timeOfDay = anchor.StartTime.TimeOfDay;
        var occurrences = await _db.Bookings.AsNoTracking()
            .Where(b => b.ResourceId == anchor.ResourceId
                && b.BookingTypeId == anchor.BookingTypeId
                && b.BookedBy == anchor.BookedBy
                && b.DeletedAt == null
                && b.StartTime >= anchor.StartTime
                && b.StartTime <= pattern.EndDate.AddDays(1))
            .OrderBy(b => b.StartTime)
            .Select(b => new { b.Id, b.StartTime, b.EndTime, b.Status, b.Title })
            .ToListAsync(ct);

        var inSeries = occurrences.Where(o => o.StartTime.TimeOfDay == timeOfDay).ToList();
        var live = inSeries.Where(o => o.Status != BookingStatus.Cancelled && o.Status != BookingStatus.Rejected).ToList();

        return Ok(new
        {
            isRecurring = true,
            patternId = pattern.Id,
            anchorBookingId = anchor.Id,
            pattern.Frequency,
            pattern.EndDate,
            pattern.DaysOfWeek,
            total = inSeries.Count,
            remaining = live.Count(o => o.StartTime > DateTime.UtcNow),
            cancelled = inSeries.Count - live.Count,
            occurrences = inSeries,
        });
    }

    /// <summary>Cancels every future occurrence of a recurring series. Past ones keep their history.</summary>
    [HttpDelete("series/{patternId:guid}")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> CancelSeries(Guid patternId, CancellationToken ct)
    {
        var pattern = await _db.RecurringPatterns.FirstOrDefaultAsync(p => p.Id == patternId, ct);
        if (pattern == null) return NotFound();

        var anchor = await _db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == pattern.BookingId, ct);
        if (anchor == null) return NotFound();

        var timeOfDay = anchor.StartTime.TimeOfDay;
        var now = DateTime.UtcNow;

        var future = await _db.Bookings
            .Where(b => b.ResourceId == anchor.ResourceId
                && b.BookingTypeId == anchor.BookingTypeId
                && b.BookedBy == anchor.BookedBy
                && b.DeletedAt == null
                && b.StartTime > now
                && b.StartTime <= pattern.EndDate.AddDays(1)
                && b.Status != BookingStatus.Cancelled
                && b.Status != BookingStatus.Rejected)
            .ToListAsync(ct);

        // Only the occurrences that actually belong to this series: another
        // one-off booking on the same resource is not ours to cancel.
        var mine = future.Where(b => b.StartTime.TimeOfDay == timeOfDay).ToList();

        foreach (var booking in mine)
        {
            booking.Status = BookingStatus.Cancelled;
            booking.UpdatedAt = now;
            await AvailabilitySlotService.ReleaseAsync(_db, booking.Id, ct);
            NotificationHelper.Queue(_db, booking.TenantId, booking.BookedBy, "BookingCancelled",
                "Series cancelled", $"Your recurring booking on {booking.StartTime:MMM d, h:mm tt} was cancelled.");
        }

        if (mine.Count > 0)
        {
            NotifyDesk(anchor.TenantId, "BookingCancelled", "Series cancelled",
                $"{mine.Count} future occurrence{(mine.Count == 1 ? "" : "s")} of a recurring booking were cancelled.");
        }

        // Past occurrences are left alone; the pattern stops here.
        pattern.EndDate = now;
        pattern.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);

        return Ok(new { cancelled = mine.Count, keptPast = future.Count - mine.Count });
    }

    // ── Revenue per slot (spec 2.5) ─────────────────────────────
    // "Revenue per resource" already existed and answers a different
    // question: which room earns most. This answers which *hour of the day*
    // earns most, which is the one an operator prices and staffs against —
    // a 9am that bills half of what 6pm bills is a pricing decision, not a
    // resource decision.
    /// <summary>Revenue, bookings and average value grouped by hour of the day, over a date range.</summary>
    [HttpGet("reports/revenue-per-slot")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> GetRevenuePerSlot(
        [FromQuery] Guid tenantId,
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] Guid? branchId = null,
        // Minutes east of UTC. An hour-of-day report read in UTC would put a
        // Colombo evening booking in the small hours, so the caller says
        // which clock it means - the same convention the dashboards use.
        [FromQuery] int tz = 0)
    {
        from = DateTimeUtil.AsUtc(from);
        to = DateTimeUtil.AsUtc(to);
        if (to < from) return BadRequest(new { message = "`to` must not be before `from`." });

        var query = _db.Bookings.AsNoTracking()
            .Where(b => b.TenantId == tenantId && b.StartTime >= from && b.StartTime <= to && b.DeletedAt == null);
        if (branchId.HasValue)
        {
            var branchResources = _db.Resources.AsNoTracking()
                .Where(r => r.TenantId == tenantId && r.BranchId == branchId.Value)
                .Select(r => r.Id);
            query = query.Where(b => branchResources.Contains(b.ResourceId));
        }

        var bookings = await query
            .Select(b => new { b.StartTime, b.EndTime, b.Status, b.TotalCost, b.AttendeeCount })
            .ToListAsync();

        // Money only counts once it is honoured. A cancelled or no-show
        // booking still occupied the slot, so it is counted separately
        // rather than dropped - that gap is the point of the report.
        static bool Earned(Models.BookingStatus status) =>
            status is Models.BookingStatus.Completed or Models.BookingStatus.CheckedIn or Models.BookingStatus.InProgress
                or Models.BookingStatus.Confirmed;

        var offset = TimeSpan.FromMinutes(tz);
        var slots = Enumerable.Range(0, 24).Select(hour =>
        {
            var inHour = bookings.Where(b => (b.StartTime + offset).Hour == hour).ToList();
            var earned = inHour.Where(b => Earned(b.Status)).ToList();
            var lost = inHour.Where(b => b.Status is Models.BookingStatus.Cancelled or Models.BookingStatus.NoShow
                or Models.BookingStatus.Rejected or Models.BookingStatus.WeatherCancelled).ToList();
            var revenue = earned.Sum(b => b.TotalCost ?? 0m);

            return new
            {
                hour,
                label = $"{(hour % 12 == 0 ? 12 : hour % 12)}{(hour < 12 ? "am" : "pm")}",
                bookings = inHour.Count,
                earnedBookings = earned.Count,
                lostBookings = lost.Count,
                guests = inHour.Sum(b => b.AttendeeCount ?? 1),
                revenue,
                averageValue = earned.Count > 0 ? Math.Round(revenue / earned.Count, 2) : 0m,
                // What the slot would have taken had nothing fallen through,
                // valued at this slot's own average rather than the day's.
                forgoneRevenue = earned.Count > 0 ? Math.Round(revenue / earned.Count * lost.Count, 2) : 0m,
            };
        }).ToList();

        var used = slots.Where(s => s.bookings > 0).ToList();
        var total = slots.Sum(s => s.revenue);

        return Ok(new
        {
            from,
            to,
            tz,
            totalRevenue = total,
            totalBookings = slots.Sum(s => s.bookings),
            busiestHour = used.Count == 0 ? (int?)null : used.OrderByDescending(s => s.bookings).First().hour,
            richestHour = used.Count == 0 ? (int?)null : used.OrderByDescending(s => s.revenue).First().hour,
            averagePerBooking = slots.Sum(s => s.earnedBookings) > 0
                ? Math.Round(total / slots.Sum(s => s.earnedBookings), 2)
                : 0m,
            forgoneRevenue = slots.Sum(s => s.forgoneRevenue),
            // Every hour, including the empty ones: a gap in the trading day
            // is a finding, and dropping it would hide it.
            slots,
        });
    }

    // ── GET /api/bookings/my-no-show-rate ───────────────────────
    // Customer-scoped historical no-show rate, consumed by the agentic
    // pipeline's predict_no_show_probability tool (a real historical-rate
    // heuristic, not a trained model) as an informational validation note —
    // never used to deny a booking. Same NoShow data GetNoShowStats already
    // uses, but scoped to the caller's own bookings, matching the existing
    // "a Customer only ever sees their own" pattern (see GetAll).
    /// <summary>The calling customer's own historical no-show rate, for the agentic pipeline's informational risk note.</summary>
    [HttpGet("my-no-show-rate")]
    public async Task<IActionResult> GetMyNoShowRate()
    {
        var (callerId, _) = CallerIdentity();
        if (callerId == null) return Unauthorized();

        var past = await _db.Bookings.AsNoTracking()
            .Where(b => b.BookedBy == callerId && b.DeletedAt == null
                && (b.Status == Models.BookingStatus.Completed || b.Status == Models.BookingStatus.NoShow))
            .CountAsync();
        var noShows = await _db.Bookings.AsNoTracking()
            .Where(b => b.BookedBy == callerId && b.DeletedAt == null && b.Status == Models.BookingStatus.NoShow)
            .CountAsync();

        return Ok(new
        {
            totalPast = past,
            noShows,
            rate = past > 0 ? Math.Round(noShows / (double)past, 3) : 0.0
        });
    }

    // ── GET /api/bookings?tenantId=&type=&resourceId=&branchId=&dateFrom=&dateTo=&status=&page=&pageSize=
    /// <summary>Lists bookings with tenant/type/resource/branch/date/status filters, paginated. Customers only ever see their own.</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll(
        [FromQuery] Guid? tenantId,
        [FromQuery(Name = "type")] Guid? bookingTypeId,
        [FromQuery] Guid? resourceId,
        [FromQuery] Guid? branchId,
        [FromQuery] Guid? bookedBy,
        [FromQuery] DateTime? dateFrom,
        [FromQuery] DateTime? dateTo,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        page = Math.Max(page, 1);
        // The Bookings page loads its 14-day window + month grid in one call
        // (pageSize 1000). A class-based tenant has a booking per student per
        // session, so 200 rows did not even reach today.
        pageSize = Math.Clamp(pageSize, 1, 1000);

        // FR-C3: a Customer can only ever list their own bookings — any
        // bookedBy they pass is overridden, not just defaulted, so one
        // patient can't page through another patient's appointments.
        var (callerId, callerRole) = CallerIdentity();
        if (callerId == null) return Unauthorized();
        List<Guid>? customerIds = null;
        if (callerRole == Roles.Customer)
        {
            bookedBy = null;
            customerIds = await Customers.AccountIdsAsync(callerId.Value);
        }

        // A customer's bookings span businesses, and Resource is filtered by
        // the token's tenant: with the filter on, a booking made at another
        // business is counted but its row vanishes from the page. Customers
        // are already confined to their own bookings above, so for them the
        // tenant filters are dropped (soft-deletes stay explicit below).
        var source = customerIds != null ? _db.Bookings.IgnoreQueryFilters() : _db.Bookings;
        var query = source.AsNoTracking()
            .Include(b => b.Resource)
            .Include(b => b.BookingType)
            .Where(b => b.DeletedAt == null && b.BookingType.DeletedAt == null)
            .AsQueryable();

        if (tenantId.HasValue) query = query.Where(b => b.TenantId == tenantId);
        if (bookingTypeId.HasValue) query = query.Where(b => b.BookingTypeId == bookingTypeId);
        if (resourceId.HasValue) query = query.Where(b => b.ResourceId == resourceId);
        if (branchId.HasValue) query = query.Where(b => b.Resource.BranchId == branchId);
        if (customerIds != null) query = query.Where(b => customerIds.Contains(b.BookedBy));
        else if (bookedBy.HasValue) query = query.Where(b => b.BookedBy == bookedBy);
        if (dateFrom.HasValue) query = query.Where(b => b.StartTime >= DateTimeUtil.AsUtc(dateFrom.Value));
        if (dateTo.HasValue) query = query.Where(b => b.StartTime <= DateTimeUtil.AsUtc(dateTo.Value));
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<Models.BookingStatus>(status, true, out var s))
            query = query.Where(b => b.Status == s);

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(b => b.CreatedAt)
            .ThenByDescending(b => b.StartTime)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(b => new
            {
                b.Id,
                b.TenantId,
                b.ResourceId,
                ResourceName = b.Resource.Name,
                b.BookingTypeId,
                BookingTypeName = b.BookingType.Name,
                ColorHex = b.BookingType.ColorHex,
                BookingUnit = b.BookingType.BookingUnit,
                b.BookedBy,
                b.BookedFor,
                b.Title,
                b.Notes,
                b.StartTime,
                b.EndTime,
                Status = b.Status.ToString(),
                Priority = b.Priority.ToString(),
                b.AttendeeCount,
                b.TotalCost,
                b.DepartureId,
                b.TicketBreakdown,
                b.Waiver,
                b.Source,
                b.CheckInAt,
                b.ConsultationStartedAt,
                b.CheckOutAt,
                b.CreatedAt
            })
            .ToListAsync();

        return Ok(new
        {
            items,
            total,
            page,
            pageSize,
            totalPages = (int)Math.Ceiling(total / (double)pageSize)
        });
    }

    // ── POST /api/bookings/{id}/remind ─────────────────────────
    /// <summary>Sends an on-demand reminder for a booking over the given channel (defaults to Email).</summary>
    [HttpPost("{id}/remind")]
    [Authorize(Roles = "Admin,Manager,Staff")]
    public async Task<IActionResult> SendReminder(Guid id, [FromBody] SendReminderDto? dto)
    {
        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == id);
        if (booking == null || booking.DeletedAt != null) return NotFound();
        if (booking.Status == Models.BookingStatus.Cancelled)
            return BadRequest(new { message = "Cannot send a reminder for a cancelled booking." });

        var channel = string.IsNullOrWhiteSpace(dto?.Channel) ? "Email" : dto!.Channel!;

        var result = await _reminderSender.SendAsync(booking, channel);

        var reminder = new BookingReminder
        {
            BookingId = id,
            Channel = channel,
            Status = result.Status,
            SentAt = result.Status == "Sent" ? DateTime.UtcNow : null
        };

        _db.BookingReminders.Add(reminder);
        if (result.DeliveredOrSimulated)
        {
            booking.ReminderSent = true;
            booking.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync();

        // Say what really happened. "Sent" when nothing left the server is the
        // one answer that makes the whole reminder feature untrustworthy.
        var message = result.Status switch
        {
            "Sent" => $"Reminder sent via {channel}.",
            "Simulated" => $"{channel} is not configured on this server, so the reminder was logged, not sent.",
            "Skipped" => result.Detail ?? "There was nobody to send this reminder to.",
            _ => result.Detail ?? $"The {channel} reminder could not be sent.",
        };

        return result.Status is "Sent" or "Simulated"
            ? Ok(new { message, reminder.Id, reminder.Status, reminder.SentAt })
            : StatusCode(StatusCodes.Status502BadGateway, new { message, reminder.Id, reminder.Status });
    }

    // ── POST /api/bookings/bulk-schedule ───────────────────────
    // Batches affecting more than 20 bookings are routed to the Validation/Safety
    // Agent for human approval instead of being applied directly (per the
    // assignment's human-approval threshold for high-impact schedule changes).
    /// <summary>Creates many bookings at once; batches over 20 require manager approval via an AgentWorkflow.</summary>
    [HttpPost("bulk-schedule")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> BulkSchedule([FromBody] BulkScheduleDto dto)
    {
        if (dto.Bookings.Count == 0)
            return BadRequest(new { message = "No bookings provided." });

        var outcome = await RouteOrCreateBatchAsync(dto.TenantId, $"Bulk-schedule {dto.Bookings.Count} bookings", dto.Bookings);

        if (outcome.RequiresApproval)
        {
            return Accepted(new
            {
                message = "This change affects more than 20 bookings and requires manager approval before it is applied.",
                workflowId = outcome.WorkflowId
            });
        }

        var succeeded = outcome.Results.Count(r => r.Success);
        return Ok(new
        {
            total = dto.Bookings.Count,
            succeeded,
            failed = dto.Bookings.Count - succeeded,
            results = outcome.Results
        });
    }

    // ── FR-B9: recurring appointments (e.g. weekly physiotherapy) ─────────
    /// <summary>FR-B9: creates a recurring booking series (e.g. weekly physiotherapy) up to 60 occurrences.</summary>
    [HttpPost("recurring")]
    public async Task<IActionResult> CreateRecurring([FromBody] CreateRecurringBookingDto dto)
    {
        if (dto.DurationMinutes <= 0)
            return BadRequest(new { message = "DurationMinutes must be positive." });

        var firstStart = DateTimeUtil.AsUtc(dto.FirstStartTime);
        var endDate = DateTimeUtil.AsUtc(dto.EndDate).Date;
        if (endDate < firstStart.Date)
            return BadRequest(new { message = "EndDate must be on or after FirstStartTime." });

        var daysOfWeek = (dto.DaysOfWeek == null || dto.DaysOfWeek.Count == 0)
            ? new List<int> { (int)firstStart.DayOfWeek }
            : dto.DaysOfWeek;

        const int maxOccurrences = 60;
        var occurrences = new List<(DateTime Start, DateTime End)>();
        var cursorDate = firstStart.Date;
        while (cursorDate <= endDate && occurrences.Count < maxOccurrences)
        {
            if (daysOfWeek.Contains((int)cursorDate.DayOfWeek))
            {
                var occStart = cursorDate.Add(firstStart.TimeOfDay);
                if (occStart >= firstStart)
                    occurrences.Add((occStart, occStart.AddMinutes(dto.DurationMinutes)));
            }
            cursorDate = cursorDate.AddDays(1);
        }

        if (occurrences.Count == 0)
            return BadRequest(new { message = "No occurrences fall within the given range." });

        var items = occurrences
            .Select(o => new BulkBookingItem(dto.ResourceId, dto.BookingTypeId, dto.BookedBy, dto.Title, o.Start, o.End, dto.Notes))
            .ToList();

        var outcome = await RouteOrCreateBatchAsync(dto.TenantId, $"Recurring booking: {occurrences.Count} occurrence(s)", items);

        if (outcome.RequiresApproval)
        {
            return Accepted(new
            {
                message = "This recurring series creates more than 20 bookings and requires manager approval before it is applied.",
                workflowId = outcome.WorkflowId,
                totalOccurrences = occurrences.Count
            });
        }

        var created = outcome.Results.Where(r => r.Success && r.BookingId.HasValue).ToList();
        if (created.Count > 0)
        {
            _db.RecurringPatterns.Add(new RecurringPattern
            {
                BookingId = created[0].BookingId,
                Frequency = "Weekly",
                EndDate = endDate,
                DaysOfWeek = daysOfWeek
            });
            await _db.SaveChangesAsync();
        }

        return Ok(new
        {
            totalRequested = occurrences.Count,
            created = created.Count,
            skippedConflicts = outcome.Results.Count(r => !r.Success),
            results = outcome.Results
        });
    }

    // Shared by BulkSchedule and CreateRecurring: routes batches of more than
    // 20 bookings to manager approval (AgentWorkflow), otherwise creates them
    // directly with per-item conflict checking.
    private async Task<BatchOutcome> RouteOrCreateBatchAsync(Guid tenantId, string objective, List<BulkBookingItem> items)
    {
        if (items.Count > 20)
        {
            var workflow = new AgentWorkflow
            {
                TenantId = tenantId,
                Objective = objective,
                PlanJson = JsonSerializer.Serialize(items),
                Status = "AwaitingApproval",
                ApprovalStatus = "Pending"
            };
            _db.AgentWorkflows.Add(workflow);
            NotificationHelper.Queue(_db, tenantId, null, "WorkflowApproval",
                "Plan needs approval", $"\"{objective}\" affects {items.Count} booking(s) and needs your approval.");
            await _db.SaveChangesAsync();
            return new BatchOutcome(true, workflow.Id, new List<BulkItemResult>());
        }

        var results = new List<BulkItemResult>();
        var created = new List<Models.Booking>();
        foreach (var item in items)
        {
            var itemStart = DateTimeUtil.AsUtc(item.StartTime);
            var itemEnd = DateTimeUtil.AsUtc(item.EndTime);

            if (itemEnd <= itemStart)
            {
                results.Add(new BulkItemResult(null, item.ResourceId, itemStart, false, "EndTime must be after StartTime."));
                continue;
            }

            if (await HasConflictAsync(item.ResourceId, itemStart, itemEnd, excludeRejected: true))
            {
                results.Add(new BulkItemResult(null, item.ResourceId, itemStart, false, "Conflicts with an existing booking."));
                continue;
            }

            var itemRuleError = await ValidateBusinessRulesAsync(item.ResourceId, itemStart, itemEnd, item.BookingTypeId);
            if (itemRuleError != null)
            {
                results.Add(new BulkItemResult(null, item.ResourceId, itemStart, false, itemRuleError));
                continue;
            }

            var booking = new Booking
            {
                TenantId = tenantId,
                ResourceId = item.ResourceId,
                BookingTypeId = item.BookingTypeId,
                BookedBy = item.BookedBy,
                Title = item.Title,
                Notes = item.Notes,
                StartTime = itemStart,
                EndTime = itemEnd,
                Status = Models.BookingStatus.Confirmed,
                Priority = Models.BookingPriority.Normal
            };
            _db.Bookings.Add(booking);
            created.Add(booking);
            results.Add(new BulkItemResult(booking.Id, item.ResourceId, itemStart, true, null));
        }

        await BookingExclusivity.ApplyManyAsync(_db, created);
        await _db.SaveChangesAsync();
        return new BatchOutcome(false, null, results);
    }

    private record BatchOutcome(bool RequiresApproval, Guid? WorkflowId, List<BulkItemResult> Results);
    private record ConflictCandidate(
        Guid Id,
        Guid ResourceId,
        string ResourceName,
        string Title,
        DateTime StartTime,
        DateTime EndTime,
        Guid BookingTypeId,
        Models.BookingType BookingType,
        Models.Resource Resource,
        Guid? DepartureId);

    // ── GET /api/bookings/conflicts ─────────────────────────────
    // Detects overlapping bookings on the same resource. Under normal operation
    // conflict checks at creation time prevent this, so any hits here point to a
    // data-integrity issue (e.g. a bulk import or a race condition) worth reviewing.
    /// <summary>Detects overlapping bookings on the same resource - normally empty; a data-integrity check.</summary>
    [HttpGet("conflicts")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> GetConflicts(
        [FromQuery] Guid tenantId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to)
    {
        var query = _db.Bookings.AsNoTracking()
            .Include(b => b.Resource)
            .Where(b => b.TenantId == tenantId
                && b.DeletedAt == null
                && b.Status != Models.BookingStatus.Cancelled
                && b.Status != Models.BookingStatus.Rejected);

        if (from.HasValue) query = query.Where(b => b.EndTime >= DateTimeUtil.AsUtc(from.Value));
        if (to.HasValue) query = query.Where(b => b.StartTime <= DateTimeUtil.AsUtc(to.Value));

        var bookings = await query
            .Select(b => new ConflictCandidate(
                b.Id,
                b.ResourceId,
                b.Resource.Name,
                b.Title,
                b.StartTime,
                b.EndTime,
                b.BookingTypeId,
                b.BookingType,
                b.Resource,
                b.DepartureId))
            .ToListAsync();

        // The capacity a sailing was sold against: a departure may license
        // fewer seats than the vessel holds, and that override decides
        // whether the resource is shared at all.
        var departureIds = bookings.Where(b => b.DepartureId != null).Select(b => b.DepartureId!.Value).Distinct().ToList();
        var departures = departureIds.Count == 0
            ? new Dictionary<Guid, Models.Departure>()
            : await _db.Departures.AsNoTracking()
                .Where(d => departureIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id);

        Models.Departure? DepartureOf(Guid? id) =>
            id != null && departures.TryGetValue(id.Value, out var d) ? d : null;

        // Two bookings of the same type starting together on one resource
        // are one group session (a class register, a gym class), not a
        // clash - a 14-student lesson would otherwise report 91 conflicts.
        // Plain gym-floor visits share a zone by design and are skipped too.
        static bool SharesFloor(Models.BookingType t) => GymConfig.KindOf(t) == GymConfig.Access;
        // School exams / assignments are records against a student, not
        // time on the teacher: an essay "set Monday, due next Monday" is
        // not a week-long clash with every lesson in between.
        static bool IsRecordOnly(Models.BookingType t) => SchoolConfig.KindOf(t) is SchoolConfig.Exam or SchoolConfig.Assignment;

        var conflicts = new List<object>();
        foreach (var group in bookings.GroupBy(b => b.ResourceId))
        {
            var sorted = group.OrderBy(b => b.StartTime).ToList();
            for (var i = 0; i < sorted.Count - 1; i++)
            {
                for (var j = i + 1; j < sorted.Count; j++)
                {
                    if (sorted[j].StartTime >= sorted[i].EndTime) break; // sorted by start; no overlap possible beyond this point
                    if (sorted[i].BookingTypeId == sorted[j].BookingTypeId && sorted[i].StartTime == sorted[j].StartTime) continue;
                    if (SharesFloor(sorted[i].BookingType) && SharesFloor(sorted[j].BookingType)) continue;
                    if (IsRecordOnly(sorted[i].BookingType) || IsRecordOnly(sorted[j].BookingType)) continue;
                    // A shared vessel sells seats, not exclusive use of the
                    // trip, so two reservations on one 12:00 sailing are two
                    // parties aboard - the same rule Create and Reschedule
                    // already booked them under.
                    if (CapacityRules.ShareOneSailing(
                            sorted[i].Resource,
                            sorted[i].BookingType, DepartureOf(sorted[i].DepartureId),
                            sorted[j].BookingType, DepartureOf(sorted[j].DepartureId))) continue;
                    conflicts.Add(new
                    {
                        resourceId = group.Key,
                        resourceName = sorted[i].ResourceName,
                        bookingA = new { sorted[i].Id, sorted[i].Title, sorted[i].StartTime, sorted[i].EndTime },
                        bookingB = new { sorted[j].Id, sorted[j].Title, sorted[j].StartTime, sorted[j].EndTime }
                    });
                }
            }
        }

        return Ok(new { totalConflicts = conflicts.Count, conflicts });
    }

    /// <summary>Gets a single booking by id.</summary>
    /// <summary>Downloads this booking as a calendar file the guest can add to Google, Apple or Outlook calendar.</summary>
    /// <remarks>
    /// A plain .ics rather than a Google Calendar integration: it needs no API
    /// key, no OAuth consent screen and no rate limit, and it works in every
    /// calendar app rather than one. The guest gets a reminder their own
    /// device raises, which still fires when our SMS or push does not.
    ///
    /// Open to the guest on the booking and to staff; a booking belonging to
    /// someone else is a 403, the same rule GetById applies.
    /// </remarks>
    [HttpGet("{id}/calendar.ics")]
    public async Task<IActionResult> GetCalendarFile(Guid id, CancellationToken ct)
    {
        var (callerId, callerRole) = CallerIdentity();
        if (callerId == null) return Unauthorized();

        var booking = await _db.Bookings.AsNoTracking().IgnoreQueryFilters()
            .Include(b => b.Resource)
            .Include(b => b.BookingType)
            .FirstOrDefaultAsync(b => b.Id == id && b.DeletedAt == null, ct);
        if (booking == null) return NotFound(new { message = "Booking not found." });

        if (callerRole == Roles.Customer)
        {
            var mine = await Customers.AccountIdsAsync(callerId.Value);
            if (!mine.Contains(booking.BookedBy) && !(booking.BookedFor.HasValue && mine.Contains(booking.BookedFor.Value)))
                return Forbid();
        }
        else if (!Guid.TryParse(User.FindFirst("tenantId")?.Value, out var staffTenant) || staffTenant != booking.TenantId)
        {
            return Forbid();
        }

        var tenantName = await _db.Tenants.AsNoTracking().IgnoreQueryFilters()
            .Where(t => t.Id == booking.TenantId).Select(t => t.Name).FirstOrDefaultAsync(ct);

        var what = booking.BookingType?.Name ?? booking.Title ?? "Booking";
        var where = booking.Resource?.Name;
        var cancelled = booking.Status is Models.BookingStatus.Cancelled
                     or Models.BookingStatus.Rejected
                     or Models.BookingStatus.WeatherCancelled;

        var ics = CalendarInvite.Build(
            bookingId: booking.Id,
            summary: tenantName is null ? what : $"{what} - {tenantName}",
            startUtc: booking.StartTime,
            endUtc: booking.EndTime,
            description: string.IsNullOrWhiteSpace(booking.Notes)
                ? $"Booking reference {booking.Id}."
                : $"{booking.Notes}\n\nBooking reference {booking.Id}.",
            location: where,
            organiserName: tenantName,
            createdUtc: booking.CreatedAt,
            // A cancelled booking still hands back a file, as a CANCEL, so the
            // guest's calendar drops the entry instead of keeping a dead one.
            cancelled: cancelled);

        return File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar",
            $"booking-{booking.Id:N}.ics");
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(Guid id)
    {
        // Projected, not the raw entity + Include - Resource.Bookings cycles
        // back to this same booking, and System.Text.Json has no default
        // cycle handling, so returning the tracked/included entity directly
        // 500s. GetAll/GetMySchedule already avoid this the same way.
        // A customer opening one of their own bookings at a business other
        // than the token's: the Resource/Tenant filters would hide it (same
        // reasoning as GetAll), so they are dropped and ownership is checked
        // against the whole account instead.
        var (callerId, callerRole) = CallerIdentity();
        if (callerId == null) return Unauthorized();
        var customerIds = callerRole == Roles.Customer ? await Customers.AccountIdsAsync(callerId.Value) : null;
        var source = customerIds != null ? _db.Bookings.IgnoreQueryFilters() : _db.Bookings;

        var booking = await source.AsNoTracking()
            .Where(b => b.Id == id && b.DeletedAt == null)
            .Where(b => customerIds == null || customerIds.Contains(b.BookedBy))
            .Select(b => new
            {
                b.Id,
                b.TenantId,
                b.ResourceId,
                ResourceName = b.Resource.Name,
                b.BookingTypeId,
                BookingTypeName = b.BookingType.Name,
                ColorHex = b.BookingType.ColorHex,
                BookingUnit = b.BookingType.BookingUnit,
                b.BookedBy,
                b.BookedFor,
                b.Title,
                b.Notes,
                b.StartTime,
                b.EndTime,
                Status = b.Status.ToString(),
                Priority = b.Priority.ToString(),
                b.AttendeeCount,
                b.TotalCost,
                b.CheckInAt,
                b.FormData,
                b.DepartureId,
                b.TicketBreakdown,
                b.Waiver,
                b.Source,
                b.CreatedAt
            })
            .FirstOrDefaultAsync();
        if (booking == null) return NotFound();
        return Ok(booking);
    }

    /// <summary>Partially updates a booking's time/title/notes/status/priority/attendee count.</summary>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateBookingDto dto)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();

        if (dto.StartTime.HasValue) booking.StartTime = DateTimeUtil.AsUtc(dto.StartTime.Value);
        if (dto.EndTime.HasValue) booking.EndTime = DateTimeUtil.AsUtc(dto.EndTime.Value);
        if (!string.IsNullOrEmpty(dto.Title)) booking.Title = dto.Title;
        if (dto.Notes != null) booking.Notes = dto.Notes;
        if (dto.Status.HasValue) booking.Status = dto.Status.Value;
        if (dto.Priority.HasValue) booking.Priority = dto.Priority.Value;
        if (dto.AttendeeCount.HasValue) booking.AttendeeCount = dto.AttendeeCount.Value;
        booking.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(booking);
    }

    /// <summary>Soft-deletes a booking.</summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var booking = await _db.Bookings.FindAsync(id);
        if (booking == null || booking.DeletedAt != null) return NotFound();
        booking.DeletedAt = DateTime.UtcNow;
        booking.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return NoContent();
    }
}

// ── DTOs ──────────────────────────────────────────────────────
public record CreateBookingDto(
    Guid TenantId,
    Guid ResourceId,
    Guid BookingTypeId,
    Guid BookedBy,
    DateTime StartTime,
    DateTime EndTime,
    string? Title,
    string? Notes,
    Guid? BookedFor,
    BookingPriority Priority,
    int? AttendeeCount,
    // Tourism sub-type-specific fields collected by the booking wizard's
    // extra step (certificationLevel, bedCount, driverIncluded, ...) - see
    // docs/tourism-business-template.md. Raw JSON, not parsed server-side.
    string? FormData,
    // Fixed-departure excursion fields, all optional and all defaulted:
    // omit every one of them and the booking is created exactly as it was
    // before they existed, priced as a single unit.
    Guid? DepartureId = null,
    // "2 adults + 1 child" in one reservation. Unit prices are resolved
    // server-side from BookingType.ConfigJson, so a client cannot set its
    // own price by sending one.
    List<TicketLine>? TicketBreakdown = null,
    string? Waiver = null,
    // Booking channel: "WalkIn" | "Online" | "OTA" | free text.
    string? Source = null
);

public record UpdateBookingDto(
    DateTime? StartTime,
    DateTime? EndTime,
    string? Title,
    string? Notes,
    BookingStatus? Status,
    BookingPriority? Priority,
    int? AttendeeCount
);

public record RescheduleDto(DateTime NewStartTime, DateTime NewEndTime);
public record SetWaiverDto(string SignerName, DateTime? SignedAt, int? MinorCount);
public record SetTicketsDto(List<TicketLine> TicketBreakdown);
public record QuoteDto(Guid BookingTypeId, DateTime StartTime, List<TicketLine>? TicketBreakdown);
public record UpdateStatusDto(BookingStatus Status, string? DoctorNotes);
public record SendReminderDto(string? Channel);

public record BulkBookingItem(
    Guid ResourceId,
    Guid BookingTypeId,
    Guid BookedBy,
    string? Title,
    DateTime StartTime,
    DateTime EndTime,
    string? Notes = null
);
public record BulkScheduleDto(Guid TenantId, List<BulkBookingItem> Bookings);

public record CreateRecurringBookingDto(
    Guid TenantId,
    Guid ResourceId,
    Guid BookingTypeId,
    Guid BookedBy,
    string? Title,
    string? Notes,
    DateTime FirstStartTime,
    int DurationMinutes,
    List<int>? DaysOfWeek,
    DateTime EndDate
);
public record BulkItemResult(Guid? BookingId, Guid ResourceId, DateTime StartTime, bool Success, string? Reason);
public record ReserveEquipmentDto(Guid EquipmentItemId, decimal Quantity);
/// <summary>One entry of a booking's timeline (GET api/bookings/{id}/history).</summary>
public sealed record BookingEventResponse(
    Guid Id,
    string Type,
    string? From,
    string? To,
    Guid? ActorUserId,
    string? ActorName,
    string? ActorRole,
    string? Reason,
    DateTime At);

/// <summary>One booking stranded by a resource going out of service (GET api/bookings/affected).</summary>
public sealed record AffectedBookingResponse(
    Guid BookingId,
    string CustomerName,
    Guid CustomerId,
    Guid BookingTypeId,
    string BookingTypeName,
    DateTime StartsAt,
    DateTime EndsAt,
    string Status,
    int AttendeeCount,
    bool DepositPaid,
    decimal TotalCost);
