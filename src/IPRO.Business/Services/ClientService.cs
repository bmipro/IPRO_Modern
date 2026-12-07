using IPRO.Business.Interfaces;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;

namespace IPRO.Business.Services;

public class ClientService : IClientService
{
    private readonly IUnitOfWork _uow;

    // The database context is still asked for (every caller passes one); nothing here uses it since L01-18.
    public ClientService(IUnitOfWork uow, IPRO.DataAccess.IPRODbContext db)
    {
        _uow = uow;
    }

    // 683 (audit 2026-11-26, L01-18, D01-20, DAT-9): Create, Update, Delete, Search and Import are gone from this
    // service and its interface (TODO 737 (12)). Nothing called them, and each did its work without the rules the
    // Clients pages apply (duplicate check, contact limit, kept opt-out, the adviser's own client, the recycle bin).
    // The real paths: ClientsController.Create and Edit, ClientRecycleBin.DeleteToBinAsync, IContactImporter.

    public Task<IEnumerable<Client>> GetByAgentAsync(int agentId) =>
        _uow.Clients.FindAsync(c => c.AgentUserId == agentId);

    public Task<Client?> GetByIdAsync(int id) =>
        _uow.Clients.GetByIdAsync(id);

    // EmailOptOutAt is part of the test, not just the newsletter flag: this feeds the subscriber
    // count the agent is shown before sending, and it must match the audience NewsLetterDispatcher
    // will actually build. Without it the agent is told "142 subscribers", the send reaches 130, and
    // nothing explains the gap.
    public Task<IEnumerable<Client>> GetNewsletterSubscribersAsync(int agentId) =>
        _uow.Clients.FindAsync(c => c.AgentUserId == agentId && c.IsNewsletterSubscribed && c.EmailOptOutAt == null);

    public Task<int> GetCountAsync(int agentId) =>
        _uow.Clients.CountAsync(c => c.AgentUserId == agentId);

    public async Task AddCommentAsync(ClientComment comment)
    {
        comment.CreatedAt = DateTime.UtcNow;
        await _uow.ClientComments.AddAsync(comment);
        await _uow.SaveChangesAsync();
    }

    public Task<IEnumerable<ClientComment>> GetCommentsAsync(int clientId) =>
        _uow.ClientComments.FindAsync(cc => cc.ClientId == clientId);
}
