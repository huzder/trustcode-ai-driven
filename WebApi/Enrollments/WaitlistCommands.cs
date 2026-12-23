using System.Data;
using DataAccessLayer.UnitOfWork;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace WebApi.Enrollments;

public sealed record LeaveWaitlist(long UserId, long Id) : IRequest<WaitlistLeaveReceipt?>;

public sealed class LeaveWaitlistHandler(IUnitOfWork unitOfWork) : IRequestHandler<LeaveWaitlist, WaitlistLeaveReceipt?>
{
    public Task<WaitlistLeaveReceipt?> Handle(LeaveWaitlist request, CancellationToken ct) =>
        unitOfWork.LeaveWaitlistAsync(request.Id, request.UserId, ct);
}

public sealed record BeginWaitlistPublication(long ClassId) : IRequest<IAsyncDisposable?>;

public sealed class BeginWaitlistPublicationHandler(IServiceScopeFactory scopes)
    : IRequestHandler<BeginWaitlistPublication, IAsyncDisposable?>
{
    public async Task<IAsyncDisposable?> Handle(BeginWaitlistPublication request, CancellationToken ct)
    {
        // решение: Отдельная транзакция держит барьер зала, пока вступление коммитится и его квитанция выдаётся.
        var scope = scopes.CreateAsyncScope();
        IDbContextTransaction? transaction = null;
        var transferred = false;
        try
        {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            transaction = await unitOfWork.DbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (!await unitOfWork.LockWaitlistPublicationAsync(request.ClassId, ct))
            {
                return null;
            }

            var publication = new Publication(scope, transaction);
            transferred = true;
            return publication;
        }
        finally
        {
            if (!transferred)
            {
                await ReleaseAsync(scope, transaction);
            }
        }
    }

    private static async ValueTask ReleaseAsync(AsyncServiceScope scope, IDbContextTransaction? transaction)
    {
        try
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
        finally
        {
            await scope.DisposeAsync();
        }
    }

    private sealed class Publication(AsyncServiceScope scope, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ReleaseAsync(scope, transaction);
    }
}
