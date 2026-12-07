using IPRO.Entities;

namespace IPRO.Business.Interfaces;

public interface IClientService
{
    Task<IEnumerable<Client>> GetByAgentAsync(int agentId);
    Task<Client?> GetByIdAsync(int id);
    Task<IEnumerable<Client>> GetNewsletterSubscribersAsync(int agentId);
    Task<int> GetCountAsync(int agentId);
    Task AddCommentAsync(ClientComment comment);
    Task<IEnumerable<ClientComment>> GetCommentsAsync(int clientId);
}
