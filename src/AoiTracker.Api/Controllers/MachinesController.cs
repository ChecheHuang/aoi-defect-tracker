using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/machines")]
public class MachinesController(AoiDbContext db) : ControllerBase
{
    public sealed record MachineDto(int Id, string Code, string Line);

    /// <summary>機台清單（F8）。</summary>
    [HttpGet]
    public async Task<IReadOnlyList<MachineDto>> List(CancellationToken ct) =>
        await db.Machines
            .OrderBy(m => m.Code)
            .Select(m => new MachineDto(m.Id, m.Code, m.Line))
            .ToListAsync(ct);
}
