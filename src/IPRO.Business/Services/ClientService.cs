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

    // 683 (audit 2026-11-26, L01-18, D01-20, DAT-9): five methods nothing calls. Each did its work without the rules
    // the Clients pages apply: Create and Import with no duplicate check, contact limit or kept opt-out; Update by
    // overwriting the whole row; Search across no limit; Delete by id alone, for any adviser's client, with no
    // recycle bin. They stay on the interface (other code implements it) but refuse to run, and say where the
    // real path is, so a later change cannot bring those bugs back by calling one.
    private static NotSupportedException Unused(string method, string use) =>
        new($"ClientService.{method} is not in use: it skips the rules the Clients pages apply. Use {use}.");

    public Task<IEnumerable<Client>> GetByAgentAsync(int agentId) =>
        _uow.Clients.FindAsync(c => c.AgentUserId == agentId);

    public Task<Client?> GetByIdAsync(int id) =>
        _uow.Clients.GetByIdAsync(id);

    public Task<Client> CreateAsync(Client client) =>
        throw Unused(nameof(CreateAsync), "ClientsController.Create");

    public Task UpdateAsync(Client client) =>
        throw Unused(nameof(UpdateAsync), "ClientsController.Edit");

    // Deleting a client is ClientRecycleBin.DeleteToBinAsync (the adviser's own client, into the bin, in one
    // transaction); ClientDataEraser.EraseAsync is the erasure under it.
    public Task<IReadOnlyList<string>> DeleteAsync(int id) =>
        throw Unused(nameof(DeleteAsync), "ClientRecycleBin.DeleteToBinAsync");

    public Task<IEnumerable<Client>> SearchAsync(int agentId, string query) =>
        throw Unused(nameof(SearchAsync), "the Clients list's own search");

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

    public Task<int> ImportClientsAsync(int agentId, IEnumerable<Client> clients) =>
        throw Unused(nameof(ImportClientsAsync), "IContactImporter");
}
