namespace DataAccessLayer.UnitOfWork;

public sealed class ClassCapacityExceededException : InvalidOperationException
{
    public ClassCapacityExceededException() : base("The class does not have enough available seats.")
    {
    }

    public string Reason => "capacity-exceeded";
}
