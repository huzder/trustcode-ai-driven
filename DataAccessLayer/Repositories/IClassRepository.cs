using Common.Database.Repositories.Generic;
using DataAccessLayer.Entities;

namespace DataAccessLayer.Repositories;

public interface IClassRepository : IGenericRepository<Class>
{
    Task<Class?> GetWithEnrollmentsAsync(long id, CancellationToken ct = default);

    Task<IReadOnlyList<RoomLoadTotals>> GetRoomLoadAsync(DateOnly from, DateOnly to, long? roomId,
        CancellationToken ct = default);
}
