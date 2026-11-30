using System.Data;
using System.Data.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using QuanAnBackend.Data;
using QuanAnBackend.Hubs;
using QuanAnBackend.Models;
using QuanAnBackend.Services;
using Microsoft.AspNetCore.Authorization;

namespace QuanAnBackend.Controllers;

public record TableRequest(string TableName, int Capacity, int AreaId);

public record TableOrderItemDto(
    int Id,
    string Name,
    int Quantity,
    decimal UnitPrice,
    string Status,
    string? Note,
    bool IsTakeaway = false,
    DateTime? CreatedAt = null
);

public record TableOrderGroupDto(
    int TableId,
    List<TableOrderItemDto> Items
);

internal sealed record TableListItem(
    int id,
    string tableName,
    int capacity,
    int status,
    int areaId,
    string areaName,
    string tableType,
    decimal? amount,
    string? customerName,
    int? guestCount,
    int? linkedOrderId,
    bool isLinkPrimary,
    string? linkedWith,
    string? currentSessionType,
    int? nextReservationId,
    DateTime? nextReservationTime,
    string? nextReservationCustomerName,
    int? nextReservationGuestCount
);

[ApiController]
[Route("api/[controller]")]
public class TablesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IHubContext<OrderHub> _hub;
    private readonly NotificationService _notifications;
    private readonly TableStateService _tableState;

    public TablesController(
        AppDbContext db,
        IHubContext<OrderHub> hub,
        NotificationService notifications,
        TableStateService tableState)
    {
        _db = db;
        _hub = hub;
        _notifications = notifications;
        _tableState = tableState;
    }

    // GET api/tables?areaId=1 -> vẽ sơ đồ bàn, kèm tên khu vực, lọc theo khu vực (tùy chọn)
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetAll([FromQuery] int? areaId, [FromQuery(Name = "status")] string? statusFilter)
    {
        var connection = _db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;

        if (shouldClose)
            await connection.OpenAsync();

        var canViewOrderDetails =
            User.IsInRole("QuanLy") ||
            User.IsInRole("ThuNgan") ||
            User.IsInRole("PhucVu") ||
            User.IsInRole("Bep");

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    t.TableId,
                    t.TableName,
                    t.Capacity,
                    t.Status,
                    t.AreaId,
                    ISNULL(a.AreaName, N'') AS AreaName,
                    t.TableType,
                    COALESCE(
                        (
                            SELECT SUM(
                                oi.Quantity *
                                COALESCE(
                                    NULLIF(oi.UnitPrice, 0),
                                    mi.Price,
                                    cb.Price,
                                    0
                                )
                            )
                            FROM Orders o
                            INNER JOIN OrderItems oi
                                ON oi.OrderId = o.OrderId
                            LEFT JOIN MenuItems mi
                                ON mi.MenuItemId = oi.MenuItemId
                            LEFT JOIN Combos cb
                                ON cb.ComboId = oi.ComboId
                            WHERE o.Status = N'DangMo'
                              AND oi.Status <> N'DaHuy'
                              AND
                              (
                                  o.TableId = t.TableId
                                  OR
                                  (
                                      lk.OrderId IS NOT NULL
                                      AND o.OrderId = lk.OrderId
                                  )
                              )
                        ),
                        0
                    ) AS Amount,
                    (
                        SELECT TOP 1
                            CASE
                                WHEN NULLIF(LTRIM(RTRIM(r.CustomerName)), N'') IS NOT NULL
                                    THEN r.CustomerName
                                ELSE NULL
                            END
                        FROM Reservations r
                        WHERE
                          (
                              r.TableId = t.TableId
                              OR
                              (
                                  lk.OrderId IS NOT NULL
                                  AND EXISTS
                                  (
                                      SELECT 1
                                      FROM OrderTables linkedReservationTable
                                      WHERE linkedReservationTable.OrderId = lk.OrderId
                                        AND linkedReservationTable.TableId = r.TableId
                                  )
                              )
                          )
                          AND r.Status IN (N'DaXacNhan', N'DaNhanBan')
                        ORDER BY r.ReservationTime DESC, r.ReservationId DESC
                    ) AS ReservedCustomerName,
                    (
                        SELECT TOP 1 w.NumberOfGuests
                        FROM WaitingQueue w
                        WHERE
                          (
                              w.AssignedTableId = t.TableId
                              OR
                              (
                                  lk.OrderId IS NOT NULL
                                  AND EXISTS
                                  (
                                      SELECT 1
                                      FROM OrderTables linkedGuestTable
                                      WHERE linkedGuestTable.OrderId = lk.OrderId
                                        AND linkedGuestTable.TableId = w.AssignedTableId
                                  )
                              )
                          )
                          AND w.Status = N'DaNhanBan'
                                                ORDER BY COALESCE(w.SeatedTime, w.CheckInTime) DESC, w.QueueId DESC
                    ) AS NumberOfGuests,
                    lk.OrderId AS LinkedOrderId,
                    lk.IsPrimaryTable AS IsLinkPrimary,
                    (
                        SELECT STRING_AGG(t2.TableName, N', ')
                        FROM OrderTables ot2
                        INNER JOIN DiningTables t2 ON t2.TableId = ot2.TableId
                        WHERE ot2.OrderId = lk.OrderId
                          AND ot2.TableId <> t.TableId
                    ) AS LinkedWith
                FROM DiningTables t
                LEFT JOIN Areas a ON a.AreaId = t.AreaId
                OUTER APPLY (
                    SELECT TOP 1 ot.OrderId, ot.IsPrimaryTable
                    FROM OrderTables ot
                    INNER JOIN Orders lo
                        ON lo.OrderId = ot.OrderId
                       AND lo.Status = N'DangMo'
                    WHERE ot.TableId = t.TableId
                      AND t.Status = N'DangPhucVu'
                      AND (
                          SELECT COUNT(*)
                          FROM OrderTables x
                          WHERE x.OrderId = ot.OrderId
                      ) > 1
                    ORDER BY ot.OrderTableId DESC
                ) lk
                WHERE t.IsActive = 1
                  AND (@AreaId IS NULL OR t.AreaId = @AreaId)
                ORDER BY t.TableId;
                """;

            var areaParameter = command.CreateParameter();
            areaParameter.ParameterName = "@AreaId";
            areaParameter.Value = areaId.HasValue ? areaId.Value : DBNull.Value;
            command.Parameters.Add(areaParameter);

            var result = new List<TableListItem>();

            // Đóng DataReader trước khi gọi EF Core ở bước enrich bên dưới.
            // Nếu giữ reader mở rồi chạy thêm query trên cùng DbConnection,
            // SQL Server (khi MARS tắt) sẽ trả lỗi 500:
            // "There is already an open DataReader associated with this Connection".
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    var status = reader.GetString(3);
                    var amount = reader.GetDecimal(7);
                    var reservedCustomerName =
                        reader.IsDBNull(8) ? null : reader.GetString(8);
                    var numberOfGuests =
                        reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9);
                    var linkedOrderId =
                        reader.IsDBNull(10) ? (int?)null : reader.GetInt32(10);
                    var isLinkPrimary =
                        !reader.IsDBNull(11) && reader.GetBoolean(11);
                    var linkedWith =
                        reader.IsDBNull(12) ? null : reader.GetString(12);
                    string? customerName = reservedCustomerName;

                    if (string.IsNullOrWhiteSpace(customerName) &&
                        numberOfGuests.HasValue &&
                        numberOfGuests.Value > 0)
                    {
                        customerName = $"{numberOfGuests.Value} khách";
                    }

                    result.Add(new TableListItem(
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.GetInt32(2),
                        StatusToNumber(status),
                        reader.GetInt32(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        canViewOrderDetails && status == "DangPhucVu" ? amount : (decimal?)null,
                        canViewOrderDetails ? customerName : null,
                        canViewOrderDetails && numberOfGuests.HasValue && numberOfGuests.Value >= 0
                            ? numberOfGuests
                            : null,
                        canViewOrderDetails ? linkedOrderId : null,
                        canViewOrderDetails && isLinkPrimary,
                        canViewOrderDetails ? linkedWith : null,
                        null,
                        null,
                        null,
                        null,
                        null
                    ));
                }
            }

            var normalized = result
                .GroupBy(table => new
                {
                    table.areaId,
                    Name = NormalizeTableName(table.tableName)
                })
                .Select(group => group
                    .OrderByDescending(table => TableDisplayPriority((TableStatus)table.status))
                    .ThenByDescending(table => table.id)
                    .First())
                .OrderBy(table => table.areaName)
                .ThenBy(table => table.tableName)
                .ToList();

            normalized = await EnrichTableReservationInfoAsync(
                normalized,
                canViewOrderDetails);

            if (TryParseStatusFilter(statusFilter, out var requestedStatus))
            {
                normalized = normalized
                    .Where(table => table.status == (int)requestedStatus)
                    .ToList();
            }

            return Ok(normalized);
        }
        catch (DbException)
        {
            // Các bảng phụ tương thích như OrderTables/WaitingQueue/Combos có thể
            // chưa đồng nhất trên DB cũ. Sơ đồ bàn là chức năng lõi nên fallback
            // về EF Core thay vì trả 500 cho Web/Mobile/WinForms.
            var fallbackTables = await _db.Tables
                .AsNoTracking()
                .Where(table => table.IsActive)
                .Include(table => table.Area)
                .OrderBy(table => table.Area != null ? table.Area.AreaName : "")
                .ThenBy(table => table.TableName)
                .ToListAsync();

            var normalized = fallbackTables
                .GroupBy(table => new
                {
                    table.AreaId,
                    Name = NormalizeTableName(table.TableName)
                })
                .Select(group => group
                    .OrderByDescending(table => TableDisplayPriority(table.Status))
                    .ThenByDescending(table => table.TableId)
                    .First())
                .Select(table => new TableListItem(
                    table.TableId,
                    table.TableName,
                    table.Capacity,
                    (int)table.Status,
                    table.AreaId,
                    table.Area?.AreaName ?? "",
                    table.TableType.ToString(),
                    null,
                    null,
                    null,
                    null,
                    false,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null))
                .ToList();

            normalized = await EnrichTableReservationInfoAsync(
                normalized,
                canViewOrderDetails);

            if (TryParseStatusFilter(statusFilter, out var requestedStatus))
            {
                normalized = normalized
                    .Where(table => table.status == (int)requestedStatus)
                    .ToList();
            }

            return Ok(normalized);
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    private async Task<List<TableListItem>> EnrichTableReservationInfoAsync(
        List<TableListItem> tables,
        bool includeCustomerDetails)
    {
        if (tables.Count == 0)
            return tables;

        var now = DateTime.Now;
        var activeReservations = await _db.Reservations
            .AsNoTracking()
            .Include(reservation => reservation.Table)
            .Where(reservation =>
                reservation.ReservationTime >= now.AddDays(-1) &&
                (reservation.Status == ReservationStatus.DaXacNhan ||
                 reservation.Status == ReservationStatus.DaNhanBan))
            .ToListAsync();

        string Key(int areaId, string? tableName) =>
            $"{areaId}|{NormalizeTableName(tableName)}";

        var reservationsByPhysicalTable = activeReservations
            .Where(reservation => reservation.Table is not null)
            .GroupBy(reservation =>
                Key(reservation.Table!.AreaId, reservation.Table.TableName))
            .ToDictionary(group => group.Key, group => group.ToList());

        return tables.Select(table =>
        {
            reservationsByPhysicalTable.TryGetValue(
                Key(table.areaId, table.tableName),
                out var reservations);

            reservations ??= new List<Reservation>();

            var currentReservation = reservations
                .Where(reservation =>
                    reservation.Status == ReservationStatus.DaNhanBan)
                .OrderByDescending(reservation => reservation.ReservationTime)
                .ThenByDescending(reservation => reservation.ReservationId)
                .FirstOrDefault();

            var nextReservation = reservations
                .Where(reservation =>
                    reservation.Status == ReservationStatus.DaXacNhan &&
                    reservation.ReservationTime
                        .AddMinutes(reservation.DurationMinutes) >= now)
                .OrderBy(reservation => reservation.ReservationTime)
                .ThenBy(reservation => reservation.ReservationId)
                .FirstOrDefault();

            var displayStatus = table.status;

            if (displayStatus == (int)TableStatus.DaDat &&
                nextReservation is null &&
                currentReservation is null)
            {
                // Dữ liệu cũ có thể đã đánh dấu Đã đặt ngay từ lúc Chờ xác nhận.
                // Không để trạng thái cũ làm reservation chưa duyệt xuất hiện trên sơ đồ.
                displayStatus = (int)TableStatus.Trong;
            }

            if (displayStatus == (int)TableStatus.Trong &&
                nextReservation is not null)
            {
                // Chỉ reservation đã được Quản lý xác nhận mới xuất hiện trên sơ đồ.
                displayStatus = (int)TableStatus.DaDat;
            }

            var currentSessionType =
                table.status == (int)TableStatus.DangPhucVu
                    ? currentReservation is not null
                        ? "Reservation"
                        : "WalkIn"
                    : null;

            var displayCustomerName = currentReservation?.CustomerName;
            if (string.IsNullOrWhiteSpace(displayCustomerName) &&
                table.status != (int)TableStatus.DangPhucVu)
            {
                displayCustomerName = nextReservation?.CustomerName;
            }

            return table with
            {
                status = displayStatus,
                customerName = string.IsNullOrWhiteSpace(displayCustomerName)
                    ? table.customerName
                    : displayCustomerName,
                guestCount = table.status == (int)TableStatus.DangPhucVu &&
                             includeCustomerDetails
                    ? currentReservation?.NumberOfGuests ?? table.guestCount
                    : null,
                currentSessionType = currentSessionType,
                nextReservationId = nextReservation?.ReservationId,
                nextReservationTime = nextReservation?.ReservationTime,
                nextReservationCustomerName = includeCustomerDetails
                    ? nextReservation?.CustomerName
                    : null,
                nextReservationGuestCount = nextReservation?.NumberOfGuests
            };
        }).ToList();
    }

    private static string NormalizeTableName(string? value)
        => (value ?? "")
            .Trim()
            .ToUpperInvariant();

    private static int TableDisplayPriority(TableStatus status) => status switch
    {
        TableStatus.DangPhucVu => 400,
        TableStatus.DaDat => 300,
        TableStatus.DangDonDep => 200,
        _ => 100
    };

    private static bool TryParseStatusFilter(
        string? value,
        out TableStatus status)
    {
        status = TableStatus.Trong;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (int.TryParse(value, out var numeric) &&
            Enum.IsDefined(typeof(TableStatus), numeric))
        {
            status = (TableStatus)numeric;
            return true;
        }

        return Enum.TryParse(value.Trim(), ignoreCase: true, out status);
    }

    // WinForm đọc Status là số (khớp enum TableStatus: 0=Trong, 1=DangPhucVu,
    // 2=DaDat, 3=DangDonDep); Mobile parse được cả số lẫn chuỗi.
    private static int StatusToNumber(string? status) => status switch
    {
        "DangPhucVu" => (int)TableStatus.DangPhucVu,
        "DaDat" => (int)TableStatus.DaDat,
        "DangDonDep" => (int)TableStatus.DangDonDep,
        _ => (int)TableStatus.Trong
    };

    // =========================================================
    // GET api/tables/orders
    // Tai cac mon cua order dang mo de TableScreen co the khoi phuc
    // chi tiet khi reload app.
    // =========================================================
    [HttpGet("orders")]
    public async Task<IActionResult> GetOpenOrders()
    {
        var connection = _db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;

        if (shouldClose)
            await connection.OpenAsync();

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    COALESCE(ot.TableId, o.TableId) AS TableId,
                    oi.OrderItemId,
                    COALESCE(mi.ItemName, cb.ComboName, N'Món') AS ItemName,
                    oi.Quantity,
                    COALESCE(
                        NULLIF(oi.UnitPrice, 0),
                        mi.Price,
                        cb.Price,
                        0
                    ) AS EffectiveUnitPrice,
                    oi.Status,
                    oi.Note,
                    oi.IsTakeaway,
                    oi.CreatedAt
                FROM Orders o
                INNER JOIN OrderItems oi ON oi.OrderId = o.OrderId
                LEFT JOIN OrderTables ot ON ot.OrderId = o.OrderId
                LEFT JOIN MenuItems mi ON mi.MenuItemId = oi.MenuItemId
                LEFT JOIN Combos cb ON cb.ComboId = oi.ComboId
                WHERE o.Status = N'DangMo'
                  AND oi.Status <> N'DaHuy'
                  AND COALESCE(ot.TableId, o.TableId) IS NOT NULL
                ORDER BY COALESCE(ot.TableId, o.TableId), oi.OrderItemId;
                """;

            var groups = new Dictionary<int, List<TableOrderItemDto>>();

            await using var reader = await command.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                var tableId = reader.GetInt32(0);

                if (!groups.TryGetValue(tableId, out var items))
                {
                    items = new List<TableOrderItemDto>();
                    groups[tableId] = items;
                }

                var status = reader.GetString(5) switch
                {
                    "DangCheBien" => "Đang chế biến",
                    "DaCheBien" => "Đã xong",
                    "DaPhucVu" => "Đã phục vụ",
                    _ => "Chờ chế biến"
                };

                items.Add(
                    new TableOrderItemDto(
                        reader.GetInt32(1),
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetDecimal(4),
                        status,
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        !reader.IsDBNull(7) && reader.GetBoolean(7),
                        reader.IsDBNull(8) ? null : reader.GetDateTime(8)
                    )
                );
            }

            var result = groups
                .OrderBy(x => x.Key)
                .Select(x => new TableOrderGroupDto(x.Key, x.Value))
                .ToList();

            return Ok(result);
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    // PUT api/tables/{id}/receive -> nhận bàn. Body cũ của Mobile nếu có
    // vẫn được bỏ qua; trạng thái đặt bàn gần giờ hiện tại được đồng bộ luôn.
    [HttpPut("{id}/receive")]
    [Authorize(Roles = "QuanLy,PhucVu")]
    public async Task<IActionResult> Receive(int id)
    {
        var table = await _db.Tables.FindAsync(id);
        if (table is null) return NotFound(new { message = "Bàn không tồn tại" });

        if (table.Status == TableStatus.DangPhucVu)
            return BadRequest(new { message = "Bàn đang có khách" });
        if (table.Status == TableStatus.DangDonDep)
            return BadRequest(new { message = "Bàn đang dọn dẹp" });

        Reservation? receivedReservation = null;
        if (table.Status == TableStatus.DaDat)
        {
            var reservations = await _db.Reservations
                .Where(r => r.TableId == id && r.Status == ReservationStatus.DaXacNhan)
                .ToListAsync();
            var nearest = reservations
                .OrderBy(r => Math.Abs((r.ReservationTime - DateTime.Now).TotalMinutes))
                .FirstOrDefault();
            if (nearest is not null)
            {
                nearest.Status = ReservationStatus.DaNhanBan;
                receivedReservation = nearest;
            }
        }

        table.Status = TableStatus.DangPhucVu;
        await _db.SaveChangesAsync();

        if (receivedReservation?.CustomerId is int customerId)
        {
            await _notifications.CreateForCustomerAsync(
                customerId,
                "Đã nhận bàn",
                "Nhà hàng đã ghi nhận bạn đến nhận bàn.",
                NotificationType.DatBan,
                $"reservation-status:{receivedReservation.ReservationId}:{(int)ReservationStatus.DaXacNhan}:{(int)ReservationStatus.DaNhanBan}",
                "Reservation",
                receivedReservation.ReservationId);
        }

        await _hub.Clients.All.SendAsync("TableStatusUpdated", new
        {
            TableId = table.TableId,
            table.TableName,
            Status = table.Status
        });

        return Ok(new { Id = table.TableId, table.TableName, Status = table.Status });
    }

    // PUT api/tables/{id}/release -> trả bàn. Có xét cả OrderTables để không
    // làm mất bảo vệ của luồng ghép bàn/gộp đơn hiện có trên Mobile.
    [HttpPut("{id}/release")]
    [Authorize(Roles = "QuanLy,PhucVu,ThuNgan")]
    public async Task<IActionResult> Release(int id)
    {
        var table = await _db.Tables.FindAsync(id);
        if (table is null) return NotFound(new { message = "Bàn không tồn tại" });

        if (table.Status == TableStatus.Trong)
            return Ok(new { Id = table.TableId, table.TableName, Status = table.Status });

        var openOrderIds = new List<int>();
        var connection = _db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose) await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT DISTINCT o.OrderId
                FROM Orders o
                LEFT JOIN OrderTables ot ON ot.OrderId = o.OrderId
                WHERE o.Status = N'DangMo'
                  AND (o.TableId = @TableId OR ot.TableId = @TableId);
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@TableId";
            parameter.Value = id;
            command.Parameters.Add(parameter);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) openOrderIds.Add(reader.GetInt32(0));
        }
        finally
        {
            if (shouldClose) await connection.CloseAsync();
        }

        var openOrders = openOrderIds.Count == 0
            ? new List<Order>()
            : await _db.Orders
                .Include(o => o.OrderItems)
                .Where(o => openOrderIds.Contains(o.OrderId))
                .ToListAsync();

        if (openOrders.Any(o => o.OrderItems.Any(i => i.Status != KitchenStatus.DaHuy)))
            return BadRequest(new { message = "Bàn còn món chưa thanh toán, không thể trả bàn" });

        foreach (var o in openOrders) o.Status = OrderStatus.DaHuy;

        var finishedReservations = await _db.Reservations
            .Where(r => r.TableId == id && r.Status == ReservationStatus.DaNhanBan)
            .ToListAsync();
        foreach (var r in finishedReservations) r.Status = ReservationStatus.HoanTat;

        // Lưu Order/Reservation đã đóng trước. Nếu resolve trạng thái khi Order
        // vẫn còn DangMo trong DB, TableStateService sẽ đọc lại và giữ bàn ở
        // DangPhucVu dù người dùng vừa trả bàn.
        await _db.SaveChangesAsync();

        table.Status = await _tableState.ResolveIdleStatusAsync(id);
        await _db.SaveChangesAsync();

        foreach (var order in openOrders.Where(order => order.CustomerId.HasValue))
        {
            await _notifications.CreateForCustomerAsync(
                order.CustomerId!.Value,
                "Đơn hàng đã bị hủy",
                $"Đơn hàng #{order.OrderId} đã được nhà hàng hủy.",
                NotificationType.DonHang,
                $"order-cancelled:{order.OrderId}",
                "Order",
                order.OrderId);
        }
        foreach (var reservation in finishedReservations.Where(reservation => reservation.CustomerId.HasValue))
        {
            await _notifications.CreateForCustomerAsync(
                reservation.CustomerId!.Value,
                "Đặt bàn đã hoàn tất",
                "Lượt đặt bàn của bạn đã hoàn tất.",
                NotificationType.DatBan,
                $"reservation-status:{reservation.ReservationId}:{(int)ReservationStatus.DaNhanBan}:{(int)ReservationStatus.HoanTat}",
                "Reservation",
                reservation.ReservationId);
        }

        await _hub.Clients.All.SendAsync("TableStatusUpdated", new
        {
            TableId = table.TableId,
            table.TableName,
            Status = table.Status
        });

        return Ok(new { Id = table.TableId, table.TableName, Status = table.Status });
    }

    // GET api/tables/available?time=2026-09-28T19:00:00&durationMinutes=120
    // Dung cho man "Dat ban truoc" ben WinForm: TRUOC DAY combo chon ban dung
    // _tables.Where(Status==0) (cache tinh, load 1 lan) nen 1 ban da bi dat cho
    // HOM NAY se bien mat khoi danh sach chon cho CA CAC NGAY SAU, du khong con
    // giao gio thuc te. Endpoint nay tinh lai theo TUNG khung gio duoc yeu cau:
    // - Neu khung gio nam trong nguong "sap toi" (<=3h tu bay gio) VA ban dang
    //   DangPhucVu/DangDonDep (dang co khach that su, khong the biet truoc se
    //   xong luc nao) -> tam thoi khong cho dat.
    // - Ngoai ra chi kiem tra trung voi cac dat ban truoc (Reservations) khac
    //   dang con hieu luc tren cung ban do, theo dung khung [time, time+duration).
    [HttpGet("available")]
    [AllowAnonymous]
    [EnableRateLimiting("web-read")]
    public async Task<IActionResult> GetAvailable(
        [FromQuery] DateTime time,
        [FromQuery] int durationMinutes = Reservation.DefaultDurationMinutes,
        [FromQuery] int? areaId = null)
    {
        if (durationMinutes < Reservation.MinDurationMinutes || durationMinutes > Reservation.MaxDurationMinutes)
            return BadRequest(new { message = $"Thời lượng giữ bàn phải từ {Reservation.MinDurationMinutes} đến {Reservation.MaxDurationMinutes} phút" });

        var requestedEnd = time.AddMinutes(durationMinutes);
        var isUpcoming = time <= DateTime.Now.AddHours(3);

        var tableQuery = _db.Tables
            .Include(t => t.Area)
            .AsNoTracking()
            .Where(t => t.IsActive)
            .AsQueryable();

        if (areaId.HasValue && areaId.Value > 0)
            tableQuery = tableQuery.Where(table => table.AreaId == areaId.Value);

        var tables = await tableQuery.ToListAsync();

        // DB cũ có thể có nhiều TableId cùng tên trong một khu. Xử lý chúng
        // như cùng một bàn vật lý: chọn một TableId đại diện để thao tác nhưng
        // kiểm tra lịch đặt trên TẤT CẢ TableId trùng cũ.
        var physicalGroups = tables
            .GroupBy(t => new
            {
                t.AreaId,
                Name = NormalizeTableName(t.TableName)
            })
            .Select(group => new
            {
                Canonical = group
                    .OrderByDescending(t => TableDisplayPriority(t.Status))
                    .ThenByDescending(t => t.TableId)
                    .First(),
                AllIds = group.Select(t => t.TableId).ToHashSet(),
                EffectiveStatus = group
                    .OrderByDescending(t => TableDisplayPriority(t.Status))
                    .ThenByDescending(t => t.TableId)
                    .First()
                    .Status
            })
            .ToList();

        // Chỉ lấy đặt bàn còn hiệu lực, kể cả reservation đang gắn với một
        // TableId trùng cũ của cùng bàn vật lý.
        var activeReservations = await _db.Reservations
            .Where(r =>
                r.Status == ReservationStatus.ChoXacNhan ||
                r.Status == ReservationStatus.DaXacNhan ||
                r.Status == ReservationStatus.DaNhanBan)
            .Select(r => new
            {
                r.TableId,
                r.ReservationTime,
                r.DurationMinutes
            })
            .ToListAsync();

        var result = physicalGroups.Select(group =>
        {
            var table = group.Canonical;
            string? reason = null;

            var overlapped = activeReservations
                .Where(r => group.AllIds.Contains(r.TableId))
                .FirstOrDefault(r =>
                    time < r.ReservationTime.AddMinutes(r.DurationMinutes) &&
                    r.ReservationTime < requestedEnd);

            if (overlapped is not null)
            {
                reason =
                    $"Đã có khách đặt {overlapped.ReservationTime:HH:mm dd/MM} - " +
                    $"{overlapped.ReservationTime.AddMinutes(overlapped.DurationMinutes):HH:mm dd/MM}";
            }

            if (reason is null &&
                isUpcoming &&
                (group.EffectiveStatus == TableStatus.DangPhucVu ||
                 group.EffectiveStatus == TableStatus.DangDonDep))
            {
                reason = group.EffectiveStatus == TableStatus.DangPhucVu
                    ? "Bàn đang có khách, chưa rõ giờ trống"
                    : "Bàn đang dọn dẹp";
            }

            return new
            {
                Id = table.TableId,
                TableId = table.TableId,
                table.TableName,
                table.Capacity,
                table.AreaId,
                AreaName = table.Area != null ? table.Area.AreaName : "",
                TableType = table.TableType,
                CurrentStatus = group.EffectiveStatus,
                IsAvailable = reason is null,
                Reason = reason
            };
        })
        .OrderBy(t => t.AreaName)
        .ThenBy(t => t.TableName)
        .ToList();

        return Ok(result);
    }

    [HttpPost]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Create([FromBody] TableRequest request)
    {
        var tableName = request.TableName?.Trim() ?? "";
        if (tableName.Length == 0)
            return BadRequest(new { message = "Tên bàn không được để trống" });

        if (request.Capacity <= 0)
            return BadRequest(new { message = "Sức chứa bàn phải lớn hơn 0" });

        if (!await _db.Areas.AnyAsync(a => a.AreaId == request.AreaId))
            return BadRequest(new { message = "Khu vực không tồn tại" });

        var duplicate = await _db.Tables
            .AsNoTracking()
            .AnyAsync(t =>
                t.IsActive &&
                t.AreaId == request.AreaId &&
                t.TableName.Trim() == tableName);

        if (duplicate)
            return Conflict(new
            {
                message = $"Khu vực này đã có bàn \"{tableName}\"."
            });

        var table = new DiningTable
        {
            TableName = tableName,
            Capacity = request.Capacity,
            AreaId = request.AreaId,
            Status = TableStatus.Trong,
            IsActive = true
        };
        _db.Tables.Add(table);
        await _db.SaveChangesAsync();
        return Ok(new { Id = table.TableId, table.TableName, table.Capacity, table.AreaId, Status = table.Status });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Update(int id, [FromBody] TableRequest request)
    {
        var table = await _db.Tables.FindAsync(id);
        if (table is null || !table.IsActive) return NotFound();

        var tableName = request.TableName?.Trim() ?? "";
        if (tableName.Length == 0)
            return BadRequest(new { message = "Tên bàn không được để trống" });

        if (request.Capacity <= 0)
            return BadRequest(new { message = "Sức chứa bàn phải lớn hơn 0" });

        if (!await _db.Areas.AnyAsync(a => a.AreaId == request.AreaId))
            return BadRequest(new { message = "Khu vực không tồn tại" });

        var duplicate = await _db.Tables
            .AsNoTracking()
            .AnyAsync(t =>
                t.IsActive &&
                t.TableId != id &&
                t.AreaId == request.AreaId &&
                t.TableName.Trim() == tableName);

        if (duplicate)
            return Conflict(new
            {
                message = $"Khu vực này đã có bàn \"{tableName}\"."
            });

        table.TableName = tableName;
        table.Capacity = request.Capacity;
        table.AreaId = request.AreaId;
        await _db.SaveChangesAsync();
        return Ok(new { Id = table.TableId, table.TableName, table.Capacity, table.AreaId, Status = table.Status });
    }

    [HttpPut("{id}/status")]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> UpdateStatus(int id, [FromBody] TableStatus status)
    {
        var table = await _db.Tables.FindAsync(id);
        if (table is null || !table.IsActive) return NotFound();

        table.Status = status;
        await _db.SaveChangesAsync();

        await _hub.Clients.All.SendAsync("TableStatusUpdated", new
        {
            TableId = table.TableId,
            table.TableName,
            Status = table.Status
        });

        return Ok(new { Id = table.TableId, table.TableName, Status = table.Status });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Delete(int id)
    {
        var table = await _db.Tables.FindAsync(id);
        if (table is null)
            return NotFound(new { message = "Bàn không tồn tại" });

        // Xóa bàn theo kiểu soft-delete để lịch sử Order/Reservation/Hóa đơn
        // vẫn giữ được khóa ngoại và tên bàn cũ để tra cứu.
        if (!table.IsActive)
            return NoContent();

        if (table.Status != TableStatus.Trong)
            return BadRequest(new { message = "Chỉ có thể xóa bàn đang trống" });

        var hasActiveReservation = await _db.Reservations
            .AsNoTracking()
            .AnyAsync(reservation =>
                reservation.TableId == id &&
                (
                    reservation.Status == ReservationStatus.ChoXacNhan ||
                    reservation.Status == ReservationStatus.DaXacNhan ||
                    reservation.Status == ReservationStatus.DaNhanBan
                ));

        if (hasActiveReservation)
        {
            return BadRequest(new
            {
                message =
                    "Bàn đang có yêu cầu/đặt bàn còn hiệu lực. " +
                    "Hãy hủy hoặc hoàn tất lượt đặt bàn trước khi xóa."
            });
        }

        var hasOpenOrder = await _db.Orders
            .AsNoTracking()
            .AnyAsync(order =>
                order.TableId == id &&
                order.Status == OrderStatus.DangMo);

        // Bàn ghép có thể không nằm ở Orders.TableId mà nằm trong OrderTables.
        // DB cũ thiếu OrderTables thì bỏ qua nhánh này và vẫn dùng kiểm tra trực tiếp ở trên.
        if (!hasOpenOrder)
        {
            try
            {
                hasOpenOrder = await _db.Database.SqlQuery<int>($"""
                    SELECT CAST(
                        CASE WHEN EXISTS (
                            SELECT 1
                            FROM dbo.OrderTables ot
                            INNER JOIN dbo.Orders o
                                ON o.OrderId = ot.OrderId
                            WHERE ot.TableId = {id}
                              AND o.Status = N'DangMo'
                        )
                        THEN 1 ELSE 0 END
                    AS int) AS [Value];
                    """).SingleAsync() == 1;
            }
            catch (DbException)
            {
                // Tương thích database cũ chưa có OrderTables.
            }
        }

        if (hasOpenOrder)
        {
            return BadRequest(new
            {
                message =
                    "Bàn vẫn còn Order đang mở hoặc đang ghép với Order khác. " +
                    "Hãy hoàn tất/hủy Order trước khi xóa bàn."
            });
        }

        table.IsActive = false;
        table.Status = TableStatus.Trong;
        await _db.SaveChangesAsync();

        // Các client đang mở sơ đồ sẽ tải lại danh sách và bàn vừa xóa sẽ biến mất.
        await _hub.Clients.All.SendAsync("TableStatusUpdated", new
        {
            TableId = table.TableId,
            table.TableName,
            Status = table.Status,
            IsActive = false
        });

        return NoContent();
    }
}