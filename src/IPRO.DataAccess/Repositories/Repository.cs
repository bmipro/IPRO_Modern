using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess.Repositories;

public class Repository<T> : IRepository<T> where T : class
{
    protected readonly IPRODbContext _context;
    protected readonly DbSet<T> _dbSet;

    public Repository(IPRODbContext context)
    {
        _context = context;
        _dbSet = context.Set<T>();
    }

    public async Task<T?> GetByIdAsync(int id) =>
        await _dbSet.FindAsync(id);

    public async Task<IEnumerable<T>> GetAllAsync() =>
        await _dbSet.ToListAsync();

    public async Task<IEnumerable<T>> FindAsync(Expression<Func<T, bool>> predicate) =>
        await _dbSet.Where(predicate).ToListAsync();

    public async Task<T?> FirstOrDefaultAsync(Expression<Func<T, bool>> predicate) =>
        await _dbSet.FirstOrDefaultAsync(predicate);

    public async Task AddAsync(T entity) =>
        await _dbSet.AddAsync(entity);

    public async Task AddRangeAsync(IEnumerable<T> entities) =>
        await _dbSet.AddRangeAsync(entities);

    // 683 (audit 2026-11-26, D02-05): a row this context already holds is saved by change tracking, which writes
    // only the columns that changed. Every read through a repository tracks its row, and this method used to mark
    // EVERY column of such a row modified: the save then wrote the whole row as it was read, over whatever another
    // request, a webhook or a job had written since. That is how a return from PayPal wrote an empty transaction id
    // back over the one the payment notice had just stored, and how a promotion code's used-count went back to the
    // number read before its own claim (B01-02). Only a row from outside this context (built from a form, read
    // AsNoTracking, or let go by ChangeTracker.Clear) is still attached and written whole, as before. The same rule
    // AgentService.UpdateAsync has had since 593.
    public void Update(T entity)
    {
        if (_context.Entry(entity).State == EntityState.Detached) _dbSet.Update(entity);
    }

    public void Remove(T entity) =>
        _dbSet.Remove(entity);

    public async Task<int> CountAsync(Expression<Func<T, bool>>? predicate = null) =>
        predicate == null
            ? await _dbSet.CountAsync()
            : await _dbSet.CountAsync(predicate);

    public async Task<bool> ExistsAsync(Expression<Func<T, bool>> predicate) =>
        await _dbSet.AnyAsync(predicate);
}
