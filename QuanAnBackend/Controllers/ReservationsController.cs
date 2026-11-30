using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using QuanAnBackend.Data;
using QuanAnBackend.Hubs;
using QuanAnBackend.Middleware;
using QuanAnBackend.Models;
using QuanAnBackend.Services;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace QuanAnBackend.Controllers;

// DurationMinutes de null (khach cu/WinForm cu chua gui len) -> Controller se tu
// dung Reservation.DefaultDurationMinutes (30 phut) thay vi bat buoc sua Client ngay.
public record CreateReservationRequest(int TableId, string? CustomerName, string? CustomerPhone, DateTime ReservationTime, int? DurationMinutes, int NumberOfGuests, decimal DepositAmount, string? Note, bool DepositPaid = false);
public record UpdateReservationRequest(string? CustomerName, string? CustomerPhone, DateTime ReservationTime, int? DurationMinutes, int NumberOfGuests, decimal DepositAmount, string? Note, bool? DepositPaid = null);
public record ReservationTableSlot(int TableId, int NumberOfGuests);
public record CreateReservationBatchRequest(List<ReservationTableSlot> Tables, string? CustomerName, string? CustomerPhone, DateTime ReservationTime, int? DurationMinutes, decimal DepositAmount, string? Note, bool DepositPaid = false);

[ApiController]
[Route("api/[controller]")]
public class ReservationsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IHubContext<OrderHub> _hub;
    private readonly NotificationService _notifications;
    private readonly ReservationAudienceService _reservationAudience;
    private readonly TableStateService _tableState;

    public ReservationsController(
        AppDbContext db,
        IHubContext<OrderHub> hub,
        NotificationService notifications,
        ReservationAudienceService reservationAudience,
        TableStateService tableState)
    {
        _db = db;
        _hub = hub;
        _notifications = notifications;
        _reservationAudience = reservationAudience;
        _tableState = tableState;
    }

    private async Task<List<string>> GetAdminNotificationRolesAsync()
    {
        var roles = await _db.Roles
            .AsNoTracking()
            .Where(role =>
                role.RoleName == "QuanLy" ||
                role.RoleName == "Admin")
            .Select(role => role.RoleName)
            .Distinct()
            .ToListAsync();

        // Database hiện tại dùng QuanLy như tài khoản quản trị chính.
        // Fallback để thông báo vẫn hoạt động nếu bảng Roles chưa có bản ghi Admin.
        if (roles.Count == 0)
            roles.Add("QuanLy");

        return roles;
    }

    private async Task<string> CurrentActorNameAsync()
    {
        var userId = CurrentInternalUserId();
        if (!userId.HasValue)
            return "Khách hàng";

        var actor = await _db.Users
            .AsNoTracking()
            .Where(user => user.UserId == userId.Value)
            .Select(user => new
            {
                user.FullName,
                user.Username
            })
            .FirstOrDefaultAsync();

        if (actor is not null)
        {
            return string.IsNullOrWhiteSpace(actor.FullName)
                ? actor.Username
                : actor.FullName;
        }

        return User.Identity?.Name ?? "Nhân viên";
    }

    private async Task NotifyReservationDecisionAsync(
        Reservation reservation,
        ReservationStatus status,
        string actorName)
    {
        if (status is not (ReservationStatus.DaXacNhan or ReservationStatus.DaHuy))
            return;

        var tableName = reservation.Table?.TableName ?? $"Bàn #{reservation.TableId}";
        var customerName = string.IsNullOrWhiteSpace(reservation.CustomerName)
            ? "Khách"
            : reservation.CustomerName.Trim();
        var when = reservation.ReservationTime.ToString("HH:mm dd/MM/yyyy");

        var adminTitle = status == ReservationStatus.DaXacNhan
            ? "Đặt bàn đã được xác nhận"
            : "Đặt bàn đã bị hủy";

        var adminContent = status == ReservationStatus.DaXacNhan
            ? $"{actorName} đã xác nhận {tableName} lúc {when} cho {customerName}."
            : $"{actorName} đã hủy {tableName} lúc {when} của {customerName}.";

        foreach (var role in await GetAdminNotificationRolesAsync())
        {
            await _notifications.CreateAsync(
                adminTitle,
                adminContent,
                NotificationType.DatBan,
                targetRole: role,
                relatedEntityType: "Reservation",
                relatedEntityId: reservation.ReservationId,
                eventKey:
                    $"reservation-admin:{reservation.ReservationId}:{(int)status}:{role}");
        }

        if (!reservation.CustomerId.HasValue)
            return;

        var customerTitle = status == ReservationStatus.DaXacNhan
            ? "Đặt bàn của bạn đã được xác nhận"
            : "Đặt bàn của bạn đã bị hủy";

        var customerContent = status == ReservationStatus.DaXacNhan
            ? $"Nhà hàng đã xác nhận {tableName} lúc {when}. Vui lòng đến đúng giờ đã đặt."
            : $"Nhà hàng đã hủy lượt đặt {tableName} lúc {when}. Bạn có thể tạo lượt đặt mới trên website.";

        await _notifications.CreateForCustomerAsync(
            reservation.CustomerId.Value,
            customerTitle,
            customerContent,
            NotificationType.DatBan,
            $"reservation-customer-decision:{reservation.ReservationId}:{(int)status}",
            "Reservation",
            reservation.ReservationId);
    }

    private string CurrentReservationSource()
        => User.Identity?.IsAuthenticated == true &&
           !User.IsInRole(CustomerAccessMiddleware.CustomerRole)
            ? ReservationSources.NhanVien
            : ReservationSources.Web;

    private async Task<int?> ResolveCustomerIdAsync(string? phone)
    {
        if (User.IsInRole(CustomerAccessMiddleware.CustomerRole))
        {
            var customerId = CustomerTokens.GetCustomerId(User);
            return customerId.HasValue &&
                await _db.Customers.AnyAsync(customer => customer.CustomerId == customerId.Value)
                    ? customerId
                    : null;
        }

        if (User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(phone))
            return null;

        return await _db.Customers
            .Where(customer => customer.Phone == phone.Trim())
            .Select(customer => (int?)customer.CustomerId)
            .FirstOrDefaultAsync();
    }

    private async Task<Reservation?> FindPublicReservationAsync(string? code, string? phone)
    {
        var reservationCode = code?.Trim();
        if (reservationCode?.StartsWith('#') == true)
            reservationCode = reservationCode[1..].Trim();

        if (!int.TryParse(reservationCode, out var reservationId) || reservationId <= 0)
            return null;

        var suppliedPhone = NormalizePhone(phone);
        if (suppliedPhone.Length == 0)
            return null;

        var reservation = await _db.Reservations
            .Include(r => r.Table)
            .FirstOrDefaultAsync(r => r.ReservationId == reservationId);

        return reservation is not null &&
               suppliedPhone == NormalizePhone(reservation.CustomerPhone)
            ? reservation
            : null;
    }

    private static string NormalizePhone(string? phone) =>
        string.Concat((phone ?? string.Empty).Where(char.IsDigit));

    private async Task<HashSet<int>> GetPhysicalTableIdsAsync(
        DiningTable table)
    {
        var normalizedName = table.TableName.Trim().ToUpper();

        var ids = await _db.Tables
            .AsNoTracking()
            .Where(candidate =>
                candidate.IsActive &&
                candidate.AreaId == table.AreaId &&
                candidate.TableName.Trim().ToUpper() == normalizedName)
            .Select(candidate => candidate.TableId)
            .ToListAsync();

        return ids.ToHashSet();
    }

    private static int PhysicalStatusPriority(TableStatus status) => status switch
    {
        TableStatus.DangPhucVu => 400,
        TableStatus.DaDat => 300,
        TableStatus.DangDonDep => 200,
        _ => 100
    };

    private async Task<List<DiningTable>> SynchronizePhysicalTableStateAsync(
        DiningTable table,
        DateTime? now = null)
    {
        var physicalIds = await GetPhysicalTableIdsAsync(table);
        if (physicalIds.Count == 0)
            physicalIds.Add(table.TableId);

        var status = await _tableState.ResolveIdleStatusAsync(
            table.TableId,
            now);

        var physicalTables = await _db.Tables
            .Where(candidate => physicalIds.Contains(candidate.TableId))
            .ToListAsync();

        var changed = physicalTables
            .Where(candidate => candidate.Status != status)
            .ToList();

        foreach (var candidate in changed)
            candidate.Status = status;

        if (changed.Count > 0)
            await _db.SaveChangesAsync();

        return changed;
    }

    private async Task BroadcastTableStatusesAsync(
        IEnumerable<DiningTable> tables)
    {
        foreach (var table in tables.DistinctBy(item => item.TableId))
        {
            await _hub.Clients.All.SendAsync(
                "TableStatusUpdated",
                new
                {
                    TableId = table.TableId,
                    table.TableName,
                    Status = table.Status
                });
        }
    }

    private static object ToPublicReservation(Reservation reservation) => new
    {
        Id = reservation.ReservationId,
        reservation.TableId,
        TableName = reservation.Table?.TableName ?? "Chưa xếp bàn",
        reservation.CustomerName,
        reservation.CustomerPhone,
        reservation.ReservationTime,
        reservation.NumberOfGuests,
        Status = (int)reservation.Status,
        StatusName = reservation.Status.ToString(),
        reservation.Note,
        reservation.DurationMinutes,
        HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes),
        IsHoldExpired = DateTime.Now >= reservation.ReservationTime.AddMinutes(reservation.DurationMinutes)
    };

    [HttpGet]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> GetAll([FromQuery] DateTime? date, [FromQuery] ReservationStatus? status, [FromQuery] string? keyword)
    {
        var query = _db.Reservations
            .Include(r => r.Table)!.ThenInclude(t => t!.Area)
            .Include(r => r.CancelledByUser)
            .AsNoTracking().AsQueryable();

        if (date.HasValue)
        {
            var day = date.Value.Date;
            query = query.Where(r => r.ReservationTime >= day && r.ReservationTime < day.AddDays(1));
        }
        else
        {
            query = query.Where(r => r.ReservationTime >= DateTime.Today);
        }

        if (status.HasValue) query = query.Where(r => r.Status == status.Value);

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            query = query.Where(r =>
                (r.CustomerName != null && r.CustomerName.Contains(kw)) ||
                (r.CustomerPhone != null && r.CustomerPhone.Contains(kw)) ||
                (r.Table != null && r.Table.TableName.Contains(kw)));
        }

        var result = await query
            .OrderBy(r => r.ReservationTime)
            .Select(r => new
            {
                Id = r.ReservationId,
                r.TableId,
                TableName = r.Table != null ? r.Table.TableName : "",
                AreaName = r.Table != null && r.Table.Area != null ? r.Table.Area.AreaName : "",
                r.CustomerName,
                r.CustomerPhone,
                r.ReservationTime,
                r.DurationMinutes,
                ReservationEndTime = r.ReservationTime.AddMinutes(r.DurationMinutes),
                HoldUntil = r.ReservationTime.AddMinutes(r.DurationMinutes),
                IsHoldExpired = DateTime.Now >= r.ReservationTime.AddMinutes(r.DurationMinutes),
                r.NumberOfGuests,
                Status = r.Status,
                r.DepositAmount,
                r.DepositPaid,
                r.BookingGroupId,
                r.Note,
                CancelledByUserName = r.CancelledByUser != null ? r.CancelledByUser.Username : null,
                r.CancelledAt
            })
            .ToListAsync();

        return Ok(result);
    }

    [HttpGet("last-by-phone")]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> GetLastByPhone([FromQuery] string? phone)
    {
        var p = phone?.Trim();
        if (string.IsNullOrEmpty(p)) return Ok(new { Found = false });

        var customer = await _db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Phone == p);

        var history = await _db.Reservations.AsNoTracking()
            .Include(r => r.Table)
            .Where(r => r.CustomerPhone == p)
            .OrderByDescending(r => r.ReservationTime)
            .ToListAsync();
        var last = history.FirstOrDefault();

        if (customer is null && last is null) return Ok(new { Found = false });

        return Ok(new
        {
            Found = true,
            IsMember = customer is not null,
            CustomerId = customer?.CustomerId,
            MemberLevel = (int?)customer?.MemberLevel,
            LoyaltyPoint = customer?.LoyaltyPoint,
            CustomerName = customer?.FullName ?? last?.CustomerName,
            ReservationCount = history.Count,
            LastTableName = last?.Table?.TableName,
            LastReservationTime = last?.ReservationTime,
            LastNumberOfGuests = last?.NumberOfGuests,
            LastNote = last?.Note
        });
    }

    private static readonly TimeSpan UpcomingThreshold = TimeSpan.FromHours(1);

    private static bool IsOverlapping(DateTime aStart, int aDurationMinutes, DateTime bStart, int bDurationMinutes)
    {
        var aEnd = aStart.AddMinutes(aDurationMinutes);
        var bEnd = bStart.AddMinutes(bDurationMinutes);
        return aStart < bEnd && bStart < aEnd;
    }

    // Giờ nhận đặt bàn: 08:00 - 20:30 (đồng bộ với web và WinForm).
    private static readonly TimeSpan BookingOpenTime = new(8, 0, 0);
    private static readonly TimeSpan BookingLastTime = new(20, 30, 0);

    private static IActionResult? ValidateBookingHours(DateTime reservationTime)
    {
        var t = reservationTime.TimeOfDay;
        if (t < BookingOpenTime || t > BookingLastTime)
            return new BadRequestObjectResult(new
            {
                message = "Nhà hàng chỉ nhận đặt bàn từ 08:00 đến 20:30 (đóng cửa lúc 22:00)."
            });
        return null;
    }

    private static IActionResult? ValidateDuration(int? requested, out int durationMinutes)
    {
        durationMinutes = requested.GetValueOrDefault(Reservation.DefaultDurationMinutes);
        if (durationMinutes < Reservation.MinDurationMinutes || durationMinutes > Reservation.MaxDurationMinutes)
            return new BadRequestObjectResult(new
            {
                message = $"Thời lượng giữ bàn phải từ {Reservation.MinDurationMinutes} đến {Reservation.MaxDurationMinutes} phút " +
                           $"({Reservation.MinDurationMinutes / 60.0:0.#} - {Reservation.MaxDurationMinutes / 60.0:0.#} giờ)"
            });
        return null;
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("available-tables-legacy")]
    [AllowAnonymous]
    [EnableRateLimiting("web-read")]
    public async Task<IActionResult> GetAvailableTables(
        [FromQuery] DateTime? reservationTime,
        [FromQuery] DateTime? time,
        [FromQuery] int durationMinutes = Reservation.DefaultDurationMinutes,
        [FromQuery] int? areaId = null)
    {
        var targetTime = reservationTime ?? time ?? DateTime.Now;
        if (durationMinutes < Reservation.MinDurationMinutes || durationMinutes > Reservation.MaxDurationMinutes)
            durationMinutes = Reservation.DefaultDurationMinutes;

        var requestedEnd = targetTime.AddMinutes(durationMinutes);
        var isUpcoming = targetTime <= DateTime.Now.Add(UpcomingThreshold);

        var query = _db.Tables
            .Include(t => t.Area)
            .AsNoTracking()
            .Where(t => t.IsActive);
        if (areaId.HasValue && areaId.Value > 0)
        {
            query = query.Where(t => t.AreaId == areaId.Value);
        }
        var tables = await query.ToListAsync();

        var activeReservations = await _db.Reservations
            .Where(r => r.Status == ReservationStatus.ChoXacNhan || r.Status == ReservationStatus.DaXacNhan || r.Status == ReservationStatus.DaNhanBan)
            .Select(r => new
            {
                r.TableId,
                r.ReservationTime,
                r.DurationMinutes
            })
            .ToListAsync();

        var result = tables.Select(t =>
        {
            string? reason = null;
            var overlapped = activeReservations
                .Where(r => r.TableId == t.TableId)
                .FirstOrDefault(r => targetTime < r.ReservationTime.AddMinutes(r.DurationMinutes) && r.ReservationTime < requestedEnd);

            if (overlapped is not null)
                reason = $"Đã có khách đặt {overlapped.ReservationTime:HH:mm dd/MM} - {overlapped.ReservationTime.AddMinutes(overlapped.DurationMinutes):HH:mm dd/MM}";

            if (reason is null && isUpcoming && (t.Status == TableStatus.DangPhucVu || t.Status == TableStatus.DangDonDep || t.Status == TableStatus.DaDat))
            {
                reason = t.Status switch
                {
                    TableStatus.DangPhucVu => "Bàn đang có khách, chưa rõ giờ trống",
                    TableStatus.DangDonDep => "Bàn đang dọn dẹp",
                    TableStatus.DaDat => "Bàn đã được đặt trước",
                    _ => "Bàn tạm thời không khả dụng"
                };
            }

            return new
            {
                Id = t.TableId,
                TableId = t.TableId,
                TableName = t.TableName,
                Capacity = t.Capacity,
                AreaId = t.AreaId,
                AreaName = t.Area != null ? t.Area.AreaName : "",
                CurrentStatus = t.Status,
                IsAvailable = reason is null,
                Reason = reason
            };
        })
        .Where(t => t.IsAvailable)
        .OrderBy(t => t.AreaName).ThenBy(t => t.TableName)
        .ToList();

        return Ok(result);
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("web-legacy")]
    [AllowAnonymous]
    [EnableRateLimiting("web-booking")]
    public async Task<IActionResult> CreateWeb([FromBody] System.Text.Json.JsonElement payload)
    {
        if (payload.TryGetProperty("tables", out var tablesProp) && tablesProp.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var batchRequest = System.Text.Json.JsonSerializer.Deserialize<CreateReservationBatchRequest>(
                payload.GetRawText(), 
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (batchRequest != null) return await CreateBatch(batchRequest);
        }
        var singleRequest = System.Text.Json.JsonSerializer.Deserialize<CreateReservationRequest>(
            payload.GetRawText(), 
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (singleRequest != null) return await Create(singleRequest);
        return BadRequest(new { message = "Dữ liệu đặt bàn không hợp lệ." });
    }

    [HttpPost]
    [AllowAnonymous]
    [EnableRateLimiting("web-booking")]
    public async Task<IActionResult> Create([FromBody] CreateReservationRequest request)
    {
        if (request.NumberOfGuests < 1)
            return BadRequest(new { message = "Số lượng khách phải từ 1 trở lên" });

        if (request.DepositAmount < 0)
            return BadRequest(new { message = "Tiền cọc không được âm" });

        if (request.ReservationTime < DateTime.Now.AddMinutes(-5))
            return BadRequest(new { message = "Giờ đến phải ở hiện tại hoặc trong tương lai" });

        var hoursError = ValidateBookingHours(request.ReservationTime);
        if (hoursError is not null) return hoursError;

        var durationError = ValidateDuration(request.DurationMinutes, out var durationMinutes);
        if (durationError is not null) return durationError;

        await using var reservationTransaction =
            await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var table = await _db.Tables.FindAsync(request.TableId);
        if (table is null || !table.IsActive)
            return BadRequest(new { message = "Bàn không tồn tại hoặc đã ngừng sử dụng" });

        if (request.NumberOfGuests > table.Capacity)
            return BadRequest(new { message = $"Bàn chỉ chứa tối đa {table.Capacity} khách" });

        var physicalTableIds = await GetPhysicalTableIdsAsync(table);
        if (physicalTableIds.Count == 0)
            physicalTableIds.Add(table.TableId);

        var physicalStatuses = await _db.Tables
            .AsNoTracking()
            .Where(candidate => physicalTableIds.Contains(candidate.TableId))
            .Select(candidate => candidate.Status)
            .ToListAsync();
        var effectiveStatus = physicalStatuses
            .OrderByDescending(PhysicalStatusPriority)
            .FirstOrDefault();

        var isUpcoming = request.ReservationTime <= DateTime.Now.Add(UpcomingThreshold);
        if (isUpcoming &&
            (effectiveStatus == TableStatus.DangPhucVu ||
             effectiveStatus == TableStatus.DangDonDep ||
             effectiveStatus == TableStatus.DaDat))
        {
            return BadRequest(new
            {
                message = "Bàn đang có khách/đang dọn dẹp/đã được giữ chỗ - vui lòng chọn giờ đến xa hơn hoặc bàn khác"
            });
        }

        var conflict = await _db.Reservations
            .Where(r =>
                physicalTableIds.Contains(r.TableId) &&
                (r.Status == ReservationStatus.ChoXacNhan ||
                 r.Status == ReservationStatus.DaXacNhan ||
                 r.Status == ReservationStatus.DaNhanBan))
            .ToListAsync();
        var overlapped = conflict.FirstOrDefault(r => IsOverlapping(request.ReservationTime, durationMinutes, r.ReservationTime, r.DurationMinutes));
        if (overlapped is not null)
            return BadRequest(new
            {
                message = $"Bàn {table.TableName} đã có lượt đặt từ {overlapped.ReservationTime:HH:mm dd/MM} " +
                           $"đến {overlapped.ReservationEndTime:HH:mm dd/MM}, vui lòng chọn khung giờ khác hoặc bàn khác"
            });

        var reservation = new Reservation
        {
            TableId = request.TableId,
            CustomerId = await ResolveCustomerIdAsync(request.CustomerPhone),
            CustomerName = request.CustomerName,
            CustomerPhone = request.CustomerPhone,
            ReservationTime = request.ReservationTime,
            DurationMinutes = durationMinutes,
            NumberOfGuests = request.NumberOfGuests,
            DepositAmount = request.DepositAmount,
            DepositPaid = request.DepositPaid && request.DepositAmount > 0,
            DepositPaidAt = request.DepositPaid && request.DepositAmount > 0
                ? DateTime.Now
                : null,
            Note = request.Note,
            Source = CurrentReservationSource(),
            Status = ReservationStatus.ChoXacNhan
        };
        _db.Reservations.Add(reservation);

        await _db.SaveChangesAsync();
        await reservationTransaction.CommitAsync();

        await _notifications.CreateForRolesAsync(
            "Có yêu cầu đặt bàn mới - chờ xác nhận",
            $"{(string.IsNullOrWhiteSpace(request.CustomerName) ? "Khách" : request.CustomerName)} yêu cầu đặt {table.TableName} lúc {request.ReservationTime:HH:mm dd/MM}",
            NotificationType.DatBan,
            new[] { "QuanLy" },
            relatedEntityType: "Reservation",
            relatedEntityId: reservation.ReservationId);

        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = reservation.ReservationId,
                Status = reservation.Status.ToString(),
                Stage = "Created",
                reservation.ReservationTime,
                HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes)
            });

        if (reservation.CustomerId.HasValue)
        {
            await _notifications.CreateForCustomerAsync(
                reservation.CustomerId.Value,
                "Yêu cầu đặt bàn đã được tiếp nhận",
                $"Yêu cầu đặt bàn tại {table.TableName} lúc {request.ReservationTime:HH:mm dd/MM} đã được tiếp nhận và đang chờ Quản lý xác nhận.",
                NotificationType.DatBan,
                $"reservation-created:{reservation.ReservationId}",
                "Reservation",
                reservation.ReservationId);
        }

        return Ok(new
        {
            Id = reservation.ReservationId,
            reservation.TableId,
            reservation.ReservationTime,
            reservation.DurationMinutes,
            HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes),
            Status = reservation.Status
        });
    }

    [HttpPost("batch")]
    [AllowAnonymous]
    [EnableRateLimiting("web-booking")]
    public async Task<IActionResult> CreateBatch([FromBody] CreateReservationBatchRequest request)
    {
        if (request.Tables is null || request.Tables.Count == 0)
            return BadRequest(new { message = "Vui lòng chọn ít nhất 1 bàn" });

        if (request.DepositAmount < 0)
            return BadRequest(new { message = "Tiền cọc không được âm" });

        var ids = request.Tables.Select(t => t.TableId).ToList();
        if (ids.Distinct().Count() != ids.Count)
            return BadRequest(new { message = "Có bàn bị chọn trùng" });

        if (request.ReservationTime < DateTime.Now.AddMinutes(-5))
            return BadRequest(new { message = "Giờ đến phải ở hiện tại hoặc trong tương lai" });

        var hoursError = ValidateBookingHours(request.ReservationTime);
        if (hoursError is not null) return hoursError;

        var durationError = ValidateDuration(request.DurationMinutes, out var durationMinutes);
        if (durationError is not null) return durationError;

        await using var batchTransaction =
            await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var tables = await _db.Tables
            .Where(t => t.IsActive && ids.Contains(t.TableId))
            .ToListAsync();
        if (tables.Count != ids.Count)
            return BadRequest(new { message = "Có bàn không tồn tại" });

        var selectedPhysicalKeys = tables
            .Select(table => new
            {
                table.AreaId,
                Name = table.TableName.Trim().ToUpper()
            })
            .ToList();

        if (selectedPhysicalKeys
            .GroupBy(key => new { key.AreaId, key.Name })
            .Any(group => group.Count() > 1))
        {
            return BadRequest(new
            {
                message = "Danh sách đang chọn trùng cùng một bàn vật lý."
            });
        }

        var physicalIdsByTableId = new Dictionary<int, HashSet<int>>();
        var allPhysicalIds = new HashSet<int>();
        foreach (var table in tables)
        {
            var physicalIds = await GetPhysicalTableIdsAsync(table);
            if (physicalIds.Count == 0)
                physicalIds.Add(table.TableId);

            physicalIdsByTableId[table.TableId] = physicalIds;
            allPhysicalIds.UnionWith(physicalIds);
        }

        var isUpcoming = request.ReservationTime <= DateTime.Now.Add(UpcomingThreshold);

        var existing = await _db.Reservations
            .Where(r =>
                allPhysicalIds.Contains(r.TableId) &&
                (r.Status == ReservationStatus.ChoXacNhan ||
                 r.Status == ReservationStatus.DaXacNhan ||
                 r.Status == ReservationStatus.DaNhanBan))
            .ToListAsync();

        foreach (var slot in request.Tables)
        {
            var table = tables.First(t => t.TableId == slot.TableId);

            if (slot.NumberOfGuests < 1)
                return BadRequest(new { message = $"Bàn {table.TableName}: số khách phải từ 1 trở lên" });
            if (slot.NumberOfGuests > table.Capacity)
                return BadRequest(new { message = $"Bàn {table.TableName} chỉ chứa tối đa {table.Capacity} khách" });

            var physicalIds = physicalIdsByTableId[table.TableId];
            var physicalStatuses = await _db.Tables
                .AsNoTracking()
                .Where(candidate => physicalIds.Contains(candidate.TableId))
                .Select(candidate => candidate.Status)
                .ToListAsync();
            var effectiveStatus = physicalStatuses
                .OrderByDescending(PhysicalStatusPriority)
                .FirstOrDefault();

            if (isUpcoming &&
                (effectiveStatus == TableStatus.DangPhucVu ||
                 effectiveStatus == TableStatus.DangDonDep ||
                 effectiveStatus == TableStatus.DaDat))
            {
                return BadRequest(new
                {
                    message = $"Bàn {table.TableName} đang có khách/đang dọn dẹp/đã được giữ chỗ, vui lòng chọn bàn khác hoặc giờ đến xa hơn"
                });
            }

            var overlapped = existing.FirstOrDefault(r =>
                physicalIds.Contains(r.TableId) &&
                IsOverlapping(
                    request.ReservationTime,
                    durationMinutes,
                    r.ReservationTime,
                    r.DurationMinutes));
            if (overlapped is not null)
                return BadRequest(new
                {
                    message = $"Bàn {table.TableName} đã có lượt đặt từ {overlapped.ReservationTime:HH:mm dd/MM} " +
                              $"đến {overlapped.ReservationEndTime:HH:mm dd/MM}"
                });
        }

        var names = string.Join(", ", request.Tables.Select(s => tables.First(t => t.TableId == s.TableId).TableName));
        var groupNote = request.Tables.Count > 1 ? $"[Đặt ghép {request.Tables.Count} bàn: {names}]" : null;
        var note = string.Join(" ", new[] { request.Note?.Trim(), groupNote }.Where(x => !string.IsNullOrWhiteSpace(x)));

        var created = new List<Reservation>();
        var first = true;
        var customerId = await ResolveCustomerIdAsync(request.CustomerPhone);
        var source = CurrentReservationSource();

        foreach (var slot in request.Tables)
        {
            var table = tables.First(t => t.TableId == slot.TableId);

            var reservation = new Reservation
            {
                TableId = table.TableId,
                CustomerId = customerId,
                CustomerName = request.CustomerName,
                CustomerPhone = request.CustomerPhone,
                ReservationTime = request.ReservationTime,
                DurationMinutes = durationMinutes,
                NumberOfGuests = slot.NumberOfGuests,
                DepositAmount = first ? request.DepositAmount : 0,
                DepositPaid = first &&
                    request.DepositPaid &&
                    request.DepositAmount > 0,
                DepositPaidAt = first &&
                    request.DepositPaid &&
                    request.DepositAmount > 0
                        ? DateTime.Now
                        : null,
                Note = string.IsNullOrWhiteSpace(note) ? null : note,
                Source = source,
                Status = ReservationStatus.ChoXacNhan
            };
            created.Add(reservation);
            first = false;
        }

        _db.Reservations.AddRange(created);
        await _db.SaveChangesAsync();

        // Một lượt đặt nhiều bàn phải dùng chung mã của dòng đầu tiên để
        // tra cứu/hủy/quá giờ xử lý cả nhóm trên Web, Mobile và WinForms.
        if (created.Count > 1)
        {
            var groupId = created[0].ReservationId;
            foreach (var reservation in created)
                reservation.BookingGroupId = groupId;

            await _db.SaveChangesAsync();
        }

        await batchTransaction.CommitAsync();

        await _notifications.CreateForRolesAsync(
            "Có yêu cầu đặt bàn mới - chờ xác nhận",
            $"{(string.IsNullOrWhiteSpace(request.CustomerName) ? "Khách" : request.CustomerName)} yêu cầu đặt {names} lúc {request.ReservationTime:HH:mm dd/MM}",
            NotificationType.DatBan,
            new[] { "QuanLy" },
            relatedEntityType: "Reservation",
            relatedEntityId: created[0].ReservationId);

        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = created[0].ReservationId,
                Status = created[0].Status.ToString(),
                Stage = "Created",
                ReservationTime = request.ReservationTime,
                HoldUntil = request.ReservationTime.AddMinutes(durationMinutes)
            });

        if (customerId.HasValue)
        {
            await _notifications.CreateForCustomerAsync(
                customerId.Value,
                "Yêu cầu đặt bàn đã được tiếp nhận",
                $"Yêu cầu đặt bàn tại {names} lúc {request.ReservationTime:HH:mm dd/MM} đã được tiếp nhận và đang chờ Quản lý xác nhận.",
                NotificationType.DatBan,
                $"reservation-batch:{created[0].ReservationId}",
                "Reservation",
                created[0].ReservationId);
        }

        return Ok(new
        {
            Id = created[0].ReservationId,
            ReservationId = created[0].ReservationId,
            Count = created.Count,
            Ids = created.Select(r => r.ReservationId).ToList(),
            ReservationTime = request.ReservationTime,
            DurationMinutes = durationMinutes,
            HoldUntil = request.ReservationTime.AddMinutes(durationMinutes)
        });
    }

    [Authorize(Roles = CustomerAccessMiddleware.CustomerRole)]
    [CustomerAccess]
    [HttpPost("me/{id:int}/cancel")]
    public async Task<IActionResult> CancelMyBooking(int id)
    {
        var customerId = await ResolveCustomerIdAsync(null);
        if (customerId is null)
            return Unauthorized(new { message = "Phiên đăng nhập không hợp lệ." });

        var selected = await _db.Reservations
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate =>
                candidate.ReservationId == id &&
                candidate.CustomerId == customerId.Value);
        if (selected is null)
            return NotFound(new { message = "Không tìm thấy đặt bàn của bạn." });

        var groupId = selected.BookingGroupId ?? selected.ReservationId;
        var rows = await _db.Reservations
            .Include(candidate => candidate.Table)
            .Where(candidate =>
                candidate.CustomerId == customerId.Value &&
                (candidate.ReservationId == groupId ||
                 candidate.BookingGroupId == groupId))
            .ToListAsync();

        var cancellable = rows
            .Where(candidate =>
                candidate.Status is ReservationStatus.ChoXacNhan
                    or ReservationStatus.DaXacNhan
                    or ReservationStatus.DaNhanBan)
            .ToList();

        if (cancellable.Count == 0 ||
            cancellable.Any(candidate => candidate.ReservationTime <= DateTime.Now))
        {
            return BadRequest(new { message = "Đặt bàn hiện tại không đủ điều kiện để hủy." });
        }

        foreach (var reservation in cancellable)
        {
            reservation.Status = ReservationStatus.DaHuy;
            reservation.CancelledAt = DateTime.Now;
        }

        await _db.SaveChangesAsync();

        var changedTables = new List<DiningTable>();
        foreach (var table in cancellable
            .Select(candidate => candidate.Table)
            .Where(table => table is not null)
            .Cast<DiningTable>()
            .DistinctBy(table => new
            {
                table.AreaId,
                Name = table.TableName.Trim().ToUpper()
            }))
        {
            changedTables.AddRange(
                await SynchronizePhysicalTableStateAsync(table));
        }

        await BroadcastTableStatusesAsync(changedTables);

        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = groupId,
                Status = ReservationStatus.DaHuy.ToString(),
                Stage = "Cancelled",
                ReservationTime = cancellable.Min(item => item.ReservationTime),
                HoldUntil = cancellable.Max(item =>
                    item.ReservationTime.AddMinutes(item.DurationMinutes))
            });

        var adminRoles = await GetAdminNotificationRolesAsync();
        var firstCancelled = cancellable[0];
        var cancelledTableNames = string.Join(
            ", ",
            cancellable
                .Select(item => item.Table?.TableName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct());

        foreach (var role in adminRoles)
        {
            await _notifications.CreateAsync(
                "Khách hàng đã hủy đặt bàn",
                $"{firstCancelled.CustomerName ?? "Khách"} đã hủy {cancelledTableNames} lúc {firstCancelled.ReservationTime:HH:mm dd/MM/yyyy} trên Web.",
                NotificationType.DatBan,
                targetRole: role,
                relatedEntityType: "Reservation",
                relatedEntityId: groupId,
                eventKey: $"reservation-admin-customer-cancel:{groupId}:{role}");
        }

        await _notifications.CreateForCustomerAsync(
            customerId.Value,
            "Đặt bàn đã bị hủy",
            "Đặt bàn của bạn đã được hủy theo yêu cầu.",
            NotificationType.DatBan,
            $"reservation-cancelled:{groupId}",
            "Reservation",
            groupId);

        return Ok(new
        {
            Id = groupId,
            Status = ReservationStatus.DaHuy,
            Count = cancellable.Count
        });
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("lookup-legacy")]
    [AllowAnonymous]
    public async Task<IActionResult> LookupBooking([FromQuery] string? code, [FromQuery] string? phone)
    {
        var reservation = await FindPublicReservationAsync(code, phone);
        if (reservation is null)
            return NotFound(new { message = "Không tìm thấy đặt bàn phù hợp với mã và số điện thoại." });

        return Ok(ToPublicReservation(reservation));
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("cancel-legacy")]
    [AllowAnonymous]
    public async Task<IActionResult> CancelBooking([FromQuery] string? code, [FromQuery] string? phone)
    {
        var reservation = await FindPublicReservationAsync(code, phone);
        if (reservation is null)
            return NotFound(new { message = "Không tìm thấy đặt bàn phù hợp với mã và số điện thoại." });

        if (reservation.ReservationTime <= DateTime.Now ||
            reservation.Status is not (ReservationStatus.ChoXacNhan or ReservationStatus.DaXacNhan or ReservationStatus.DaNhanBan))
            return BadRequest(new { message = "Đặt bàn hiện tại không đủ điều kiện để hủy." });

        reservation.Status = ReservationStatus.DaHuy;
        reservation.CancelledAt = DateTime.Now;
        await _db.SaveChangesAsync();

        if (reservation.Table is not null)
        {
            var changedTables = await SynchronizePhysicalTableStateAsync(
                reservation.Table);
            await BroadcastTableStatusesAsync(changedTables);
        }

        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = reservation.ReservationId,
                Status = ReservationStatus.DaHuy.ToString(),
                Stage = "CancelledLegacy",
                reservation.ReservationTime,
                HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes)
            });

        foreach (var role in await GetAdminNotificationRolesAsync())
        {
            await _notifications.CreateAsync(
                "Khách hàng đã hủy đặt bàn",
                $"{reservation.CustomerName ?? "Khách"} đã hủy {reservation.Table?.TableName ?? $"Bàn #{reservation.TableId}"} lúc {reservation.ReservationTime:HH:mm dd/MM/yyyy}.",
                NotificationType.DatBan,
                targetRole: role,
                relatedEntityType: "Reservation",
                relatedEntityId: reservation.ReservationId,
                eventKey: $"reservation-admin-legacy-cancel:{reservation.ReservationId}:{role}");
        }

        if (reservation.CustomerId.HasValue)
        {
            await _notifications.CreateForCustomerAsync(
                reservation.CustomerId.Value,
                "Đặt bàn đã bị hủy",
                "Đặt bàn của bạn đã được hủy theo yêu cầu.",
                NotificationType.DatBan,
                $"reservation-cancelled:{reservation.ReservationId}",
                "Reservation",
                reservation.ReservationId);
        }

        return Ok(new { Id = reservation.ReservationId, Status = reservation.Status });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateReservationRequest request)
    {
        var reservation = await _db.Reservations.FindAsync(id);
        if (reservation is null) return NotFound();
        if (reservation.Status != ReservationStatus.DaXacNhan)
            return BadRequest(new { message = "Chỉ có thể sửa đặt bàn đang ở trạng thái Đã xác nhận" });

        var table = await _db.Tables.FindAsync(reservation.TableId);
        if (table is not null && request.NumberOfGuests > table.Capacity)
            return BadRequest(new { message = $"Bàn chỉ chứa tối đa {table.Capacity} khách" });

        if (request.ReservationTime != reservation.ReservationTime)
        {
            var hoursError = ValidateBookingHours(request.ReservationTime);
            if (hoursError is not null) return hoursError;
        }

        var durationError = ValidateDuration(request.DurationMinutes, out var durationMinutes);
        if (durationError is not null) return durationError;

        var physicalTableIds = table is null
            ? new HashSet<int> { reservation.TableId }
            : await GetPhysicalTableIdsAsync(table);
        if (physicalTableIds.Count == 0)
            physicalTableIds.Add(reservation.TableId);

        var others = await _db.Reservations
            .Where(r =>
                r.ReservationId != id &&
                physicalTableIds.Contains(r.TableId) &&
                (r.Status == ReservationStatus.ChoXacNhan ||
                 r.Status == ReservationStatus.DaXacNhan ||
                 r.Status == ReservationStatus.DaNhanBan))
            .ToListAsync();
        var overlapped = others.FirstOrDefault(r =>
            IsOverlapping(
                request.ReservationTime,
                durationMinutes,
                r.ReservationTime,
                r.DurationMinutes));
        if (overlapped is not null)
            return BadRequest(new
            {
                message = $"Trùng lịch với lượt đặt từ {overlapped.ReservationTime:HH:mm dd/MM} đến {overlapped.ReservationEndTime:HH:mm dd/MM}"
            });

        var detailsChanged =
            reservation.CustomerName != request.CustomerName ||
            reservation.CustomerPhone != request.CustomerPhone ||
            reservation.ReservationTime != request.ReservationTime ||
            reservation.DurationMinutes != durationMinutes ||
            reservation.NumberOfGuests != request.NumberOfGuests ||
            reservation.DepositAmount != request.DepositAmount ||
            (request.DepositPaid.HasValue &&
             reservation.DepositPaid !=
                (request.DepositPaid.Value && request.DepositAmount > 0)) ||
            reservation.Note != request.Note;
        if (!string.Equals(reservation.CustomerPhone, request.CustomerPhone, StringComparison.Ordinal))
            reservation.CustomerId = null;
        reservation.CustomerName = request.CustomerName;
        reservation.CustomerPhone = request.CustomerPhone;
        reservation.ReservationTime = request.ReservationTime;
        reservation.DurationMinutes = durationMinutes;
        reservation.NumberOfGuests = request.NumberOfGuests;
        reservation.DepositAmount = request.DepositAmount;
        if (request.DepositPaid.HasValue)
        {
            var newDepositPaid =
                request.DepositPaid.Value && request.DepositAmount > 0;
            if (newDepositPaid && !reservation.DepositPaid)
                reservation.DepositPaidAt = DateTime.Now;
            else if (!newDepositPaid)
                reservation.DepositPaidAt = null;
            reservation.DepositPaid = newDepositPaid;
        }
        else if (request.DepositAmount <= 0)
        {
            reservation.DepositPaid = false;
            reservation.DepositPaidAt = null;
        }
        reservation.Note = request.Note;
        await _db.SaveChangesAsync();

        if (table is not null)
        {
            var changedTables = await SynchronizePhysicalTableStateAsync(table);
            await BroadcastTableStatusesAsync(changedTables);
        }

        if (detailsChanged)
        {
            await _hub.Clients.All.SendAsync(
                "ReservationUpdated",
                new
                {
                    ReservationId = reservation.ReservationId,
                    Status = reservation.Status.ToString(),
                    Stage = "Updated",
                    reservation.ReservationTime,
                    HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes)
                });
        }

        if (detailsChanged && reservation.CustomerId.HasValue)
        {
            var details = string.Join('\n',
                request.CustomerName ?? "",
                request.CustomerPhone ?? "",
                request.ReservationTime.ToString("O"),
                durationMinutes,
                request.NumberOfGuests,
                request.DepositAmount,
                request.Note ?? "");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(details)));
            await _notifications.CreateForCustomerAsync(
                reservation.CustomerId.Value,
                "Thông tin đặt bàn đã thay đổi",
                "Thời gian hoặc thông tin đặt bàn của bạn vừa được cập nhật.",
                NotificationType.DatBan,
                $"reservation-details:{reservation.ReservationId}:{hash}",
                "Reservation",
                reservation.ReservationId);
        }

        return Ok(new { Id = reservation.ReservationId });
    }

    [HttpPost("{id:int}/release-overdue")]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> ReleaseOverdue(int id)
    {
        var rows = await _db.Reservations
            .Include(reservation => reservation.Table)
            .Where(reservation =>
                reservation.ReservationId == id ||
                reservation.BookingGroupId == id)
            .OrderBy(reservation => reservation.ReservationId)
            .ToListAsync();

        if (rows.Count == 0)
            return NotFound(new { message = "Không tìm thấy đặt bàn." });

        var activeRows = rows
            .Where(row =>
                row.Status == ReservationStatus.DaXacNhan ||
                row.Status == ReservationStatus.ChoXacNhan)
            .ToList();

        if (activeRows.Count == 0)
            return BadRequest(new { message = "Lượt đặt bàn không còn ở trạng thái chờ khách." });

        var now = DateTime.Now;
        var holdUntil = activeRows.Max(row =>
            row.ReservationTime.AddMinutes(row.DurationMinutes));

        if (now < holdUntil)
            return BadRequest(new
            {
                message = $"Bàn vẫn đang trong thời gian giữ chỗ đến {holdUntil:HH:mm}."
            });

        var userId = CurrentInternalUserId();
        if (!userId.HasValue)
            return Unauthorized(new { message = "Không xác định được tài khoản nhân viên." });

        var areaIds = activeRows
            .Select(row => row.Table?.AreaId ?? 0)
            .Where(areaId => areaId > 0)
            .Distinct()
            .ToList();

        var allowed = false;
        foreach (var areaId in areaIds)
        {
            if (await _reservationAudience.CanHandleOverdueAsync(
                    userId.Value,
                    areaId,
                    now))
            {
                allowed = true;
                break;
            }
        }

        if (!allowed)
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "Bạn không thuộc nhóm được thông báo/phụ trách khu vực của lượt đặt bàn này."
            });

        foreach (var row in activeRows)
        {
            row.Status = ReservationStatus.KhongDen;
            row.CancelledByUserId = userId.Value;
            row.CancelledAt = now;
        }

        await _db.SaveChangesAsync();

        var changedTables = new List<DiningTable>();
        foreach (var table in activeRows
            .Select(row => row.Table)
            .Where(table => table is not null)
            .Cast<DiningTable>()
            .DistinctBy(table => new
            {
                table.AreaId,
                Name = table.TableName.Trim().ToUpper()
            }))
        {
            changedTables.AddRange(
                await SynchronizePhysicalTableStateAsync(table, now));
        }

        await BroadcastTableStatusesAsync(changedTables);

        var groupId = rows[0].BookingGroupId ?? rows[0].ReservationId;
        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = groupId,
                Status = ReservationStatus.KhongDen.ToString(),
                Stage = "ReleasedOverdue"
            });

        var firstOverdue = activeRows[0];
        foreach (var role in await GetAdminNotificationRolesAsync())
        {
            await _notifications.CreateAsync(
                "Đặt bàn đã quá giờ - khách không đến",
                $"{firstOverdue.CustomerName ?? "Khách"} không đến nhận {firstOverdue.Table?.TableName ?? $"Bàn #{firstOverdue.TableId}"}; lượt đặt lúc {firstOverdue.ReservationTime:HH:mm dd/MM/yyyy} đã được giải phóng.",
                NotificationType.DatBan,
                targetRole: role,
                relatedEntityType: "Reservation",
                relatedEntityId: groupId,
                eventKey: $"reservation-admin-no-show:{groupId}:{role}");
        }

        var customerId = rows.Select(row => row.CustomerId)
            .FirstOrDefault(value => value.HasValue);
        if (customerId.HasValue)
        {
            await _notifications.CreateForCustomerAsync(
                customerId.Value,
                "Đặt bàn đã được hủy do quá giờ",
                $"Lượt đặt bàn đã quá thời gian giữ chỗ đến {holdUntil:HH:mm} và được nhà hàng ghi nhận là không đến.",
                NotificationType.DatBan,
                $"reservation-no-show:{groupId}",
                "Reservation",
                groupId);
        }

        return Ok(new
        {
            Id = groupId,
            Status = ReservationStatus.KhongDen,
            HoldUntil = holdUntil,
            ReleasedTables = changedTables
                .Select(table => table.TableId)
                .Distinct()
                .ToList()
        });
    }

    private int? CurrentInternalUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("UserId");
        return int.TryParse(raw, out var userId) && userId > 0
            ? userId
            : null;
    }

    private async Task<IActionResult?> ValidateCancellationAccessAsync(
        Reservation reservation,
        ReservationStatus targetStatus)
    {
        if (targetStatus is not (ReservationStatus.DaHuy or ReservationStatus.KhongDen))
            return null;

        var userId = CurrentInternalUserId();
        if (!userId.HasValue)
            return Unauthorized(new { message = "Không xác định được tài khoản nhân viên." });

        if (reservation.Table is null)
            return BadRequest(new { message = "Đặt bàn chưa gắn với bàn hợp lệ." });

        var now = DateTime.Now;
        if (targetStatus == ReservationStatus.KhongDen &&
            now < reservation.ReservationTime.AddMinutes(reservation.DurationMinutes))
        {
            return BadRequest(new
            {
                message = $"Chưa hết thời gian giữ chỗ. Bàn được giữ đến {reservation.ReservationTime.AddMinutes(reservation.DurationMinutes):HH:mm}."
            });
        }

        if (!await _reservationAudience.CanHandleOverdueAsync(
                userId.Value,
                reservation.Table.AreaId,
                now))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "Bạn không thuộc nhóm quản lý/thu ngân/phục vụ đang phụ trách khu vực bàn này."
            });
        }

        return null;
    }

    [HttpPut("{id}/status")]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> UpdateStatus(int id, [FromBody] ReservationStatus status)
    {
        if (!Enum.IsDefined(status))
            return BadRequest(new { message = "Trạng thái đặt bàn không hợp lệ." });

        var reservation = await _db.Reservations.Include(r => r.Table).FirstOrDefaultAsync(r => r.ReservationId == id);
        if (reservation is null) return NotFound();

        var accessError = await ValidateCancellationAccessAsync(reservation, status);
        if (accessError is not null)
            return accessError;

        var previousStatus = reservation.Status;

        if (previousStatus == ReservationStatus.ChoXacNhan &&
            status == ReservationStatus.DaXacNhan &&
            !User.IsInRole("QuanLy"))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new
                {
                    message = "Chỉ tài khoản Quản lý mới được xác nhận yêu cầu đặt bàn."
                });
        }

        reservation.Status = status;

        if (status == ReservationStatus.DaHuy || status == ReservationStatus.KhongDen)
        {
            var userIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            reservation.CancelledByUserId = int.TryParse(userIdClaim, out var uid) ? uid : null;
            reservation.CancelledAt = DateTime.Now;
        }

        await _db.SaveChangesAsync();

        if (reservation.Table is not null)
        {
            var changedTables = await SynchronizePhysicalTableStateAsync(
                reservation.Table);
            await BroadcastTableStatusesAsync(changedTables);
        }

        if (previousStatus != status)
        {
            await _hub.Clients.All.SendAsync(
                "ReservationUpdated",
                new
                {
                    ReservationId = reservation.ReservationId,
                    Status = status.ToString(),
                    Stage = "StatusChanged",
                    reservation.ReservationTime,
                    HoldUntil = reservation.ReservationTime.AddMinutes(reservation.DurationMinutes)
                });
        }

        if (previousStatus != status)
        {
            if (status is ReservationStatus.DaXacNhan or ReservationStatus.DaHuy)
            {
                await NotifyReservationDecisionAsync(
                    reservation,
                    status,
                    await CurrentActorNameAsync());
            }
            else if (reservation.CustomerId.HasValue)
            {
                var (title, content) = status switch
                {
                    ReservationStatus.DaNhanBan => ("Đã nhận bàn", "Nhà hàng đã ghi nhận bạn đến nhận bàn và bắt đầu dùng bữa."),
                    ReservationStatus.KhongDen => ("Đặt bàn quá giờ", "Lượt đặt bàn của bạn đã bị hủy do quá thời gian nhận bàn."),
                    ReservationStatus.HoanTat => ("Đặt bàn đã hoàn tất", "Lượt đặt bàn của bạn đã hoàn tất. Cảm ơn bạn đã ghé thăm GustoPOS!"),
                    _ => ("Cập nhật đặt bàn", "Trạng thái đặt bàn của bạn vừa được cập nhật.")
                };

                await _notifications.CreateForCustomerAsync(
                    reservation.CustomerId.Value,
                    title,
                    content,
                    NotificationType.DatBan,
                    $"reservation-status:{reservation.ReservationId}:{(int)previousStatus}:{(int)status}",
                    "Reservation",
                    reservation.ReservationId);
            }
        }

        return Ok(new { Id = reservation.ReservationId, Status = reservation.Status });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "QuanLy,ThuNgan,PhucVu")]
    public async Task<IActionResult> Delete(int id)
    {
        var reservation = await _db.Reservations.Include(r => r.Table).FirstOrDefaultAsync(r => r.ReservationId == id);
        if (reservation is null) return NotFound();

        var accessError = await ValidateCancellationAccessAsync(
            reservation,
            ReservationStatus.DaHuy);
        if (accessError is not null)
            return accessError;

        var deletedReservationId = reservation.ReservationId;
        var deletedReservationTime = reservation.ReservationTime;
        var deletedDurationMinutes = reservation.DurationMinutes;
        var deletedTable = reservation.Table;

        _db.Reservations.Remove(reservation);
        await _db.SaveChangesAsync();

        if (deletedTable is not null)
        {
            var changedTables = await SynchronizePhysicalTableStateAsync(
                deletedTable);
            await BroadcastTableStatusesAsync(changedTables);
        }

        await _hub.Clients.All.SendAsync(
            "ReservationUpdated",
            new
            {
                ReservationId = deletedReservationId,
                Status = ReservationStatus.DaHuy.ToString(),
                Stage = "Deleted",
                ReservationTime = deletedReservationTime,
                HoldUntil = deletedReservationTime.AddMinutes(deletedDurationMinutes)
            });

        if (reservation.CustomerId.HasValue)
        {
            await _notifications.CreateForCustomerAsync(
                reservation.CustomerId.Value,
                "Đặt bàn đã bị hủy",
                "Đặt bàn của bạn đã được hủy.",
                NotificationType.DatBan,
                $"reservation-deleted:{reservation.ReservationId}",
                "Reservation",
                reservation.ReservationId);
        }
        return NoContent();
    }
}