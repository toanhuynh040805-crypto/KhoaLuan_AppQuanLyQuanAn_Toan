using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuanAnBackend.Data;
using QuanAnBackend.Models;
using Microsoft.AspNetCore.Authorization;

namespace QuanAnBackend.Controllers;

// "Type" nhận/trả về dạng số nguyên (0 = MonAn, 1 = ThucUong), khớp cách
// System.Text.Json mặc định chuyển đổi enum <-> số, và khớp cách các
// Controller khác trong project đang xử lý enum (KitchenStatus, TableStatus...).
public record CategoryRequest(string Name, CategoryType Type);

[ApiController]
[Route("api/[controller]")]
public class CategoriesController : ControllerBase
{
    private readonly AppDbContext _db;
    public CategoriesController(AppDbContext db) => _db = db;

    // GET api/categories -> dùng cho tab lọc trong màn Quản lý thực đơn
    // VÀ dropdown "Loại món" trong form Thêm/Sửa món ăn, thức uống.
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetAll()
        => Ok(await _db.Categories.AsNoTracking()
            .OrderBy(c => c.CategoryId)
            .Select(c => new { Id = c.CategoryId, Name = c.CategoryName, Type = c.CategoryType })
            .ToListAsync());

    [HttpPost]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Create([FromBody] CategoryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { message = "Vui lòng nhập tên loại món" });

        var categoryName = request.Name.Trim();

        var duplicate = await _db.Categories
            .AsNoTracking()
            .AnyAsync(c => c.CategoryName.Trim() == categoryName);

        if (duplicate)
        {
            return Conflict(new
            {
                message = $"Đã tồn tại loại món \"{categoryName}\"."
            });
        }

        var category = new Category
        {
            CategoryName = categoryName,
            CategoryType = request.Type
        };
        _db.Categories.Add(category);
        await _db.SaveChangesAsync();
        return Ok(new { Id = category.CategoryId, Name = category.CategoryName, Type = category.CategoryType });
    }

    [HttpPut("{id}")]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Update(int id, [FromBody] CategoryRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { message = "Vui lòng nhập tên loại món" });

        var category = await _db.Categories.FindAsync(id);
        if (category is null) return NotFound();

        var categoryName = request.Name.Trim();

        var duplicate = await _db.Categories
            .AsNoTracking()
            .AnyAsync(c =>
                c.CategoryId != id &&
                c.CategoryName.Trim() == categoryName);

        if (duplicate)
        {
            return Conflict(new
            {
                message = $"Đã tồn tại loại món \"{categoryName}\"."
            });
        }

        category.CategoryName = categoryName;
        category.CategoryType = request.Type;
        await _db.SaveChangesAsync();
        return Ok(new { Id = category.CategoryId, Name = category.CategoryName, Type = category.CategoryType });
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "QuanLy")]
    public async Task<IActionResult> Delete(int id)
    {
        var category = await _db.Categories
            .Include(c => c.MenuItems)
            .FirstOrDefaultAsync(c => c.CategoryId == id);

        if (category is null)
            return NotFound(new { message = "Loại món không tồn tại" });

        // DB cũ có thể có nhiều CategoryId cùng tên. Menu API gộp dữ liệu theo
        // tên loại nên một tab trùng có thể nhìn "trống" dù bên dưới vẫn còn
        // MenuItems. Khi xóa bản ghi trùng, chuyển toàn bộ món sang bản cùng tên
        // còn lại để giữ nguyên MenuItemId và lịch sử OrderItems.
        var duplicateTarget = await _db.Categories
            .Where(c =>
                c.CategoryId != id &&
                c.CategoryName.Trim() == category.CategoryName.Trim())
            .OrderBy(c => c.CategoryId)
            .FirstOrDefaultAsync();

        if (duplicateTarget is not null)
        {
            await using var transaction =
                await _db.Database.BeginTransactionAsync();

            foreach (var item in category.MenuItems)
                item.CategoryId = duplicateTarget.CategoryId;

            _db.Categories.Remove(category);
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            return NoContent();
        }

        if (category.MenuItems.Any())
        {
            return BadRequest(new
            {
                message =
                    $"Loại món vẫn còn {category.MenuItems.Count} món trong dữ liệu. " +
                    "Hãy chuyển hoặc xóa các món trước khi xóa loại món."
            });
        }

        _db.Categories.Remove(category);
        await _db.SaveChangesAsync();
        return NoContent();
    }
}