namespace DataAccessLayer.Repositories;

public sealed record RoomLoadTotals(DateOnly Date, long RoomId, string RoomName,
    long ClassesCount, long TotalCapacity, long BookedSeats);
