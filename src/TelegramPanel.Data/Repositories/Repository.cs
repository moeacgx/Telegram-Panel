using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace TelegramPanel.Data.Repositories;

/// <summary>
/// 通用仓储实现
/// </summary>
public class Repository<T> : IRepository<T> where T : class
{
    protected readonly AppDbContext _context;
    protected readonly DbSet<T> _dbSet;

    public Repository(AppDbContext context)
    {
        _context = context;
        _dbSet = context.Set<T>();
    }

    public virtual async Task<T?> GetByIdAsync(int id)
    {
        return await _dbSet.FindAsync(id);
    }

    public virtual async Task<IEnumerable<T>> GetAllAsync()
    {
        return await _dbSet.ToListAsync();
    }

    public virtual async Task<IEnumerable<T>> FindAsync(Expression<Func<T, bool>> predicate)
    {
        return await _dbSet.Where(predicate).ToListAsync();
    }

    public virtual async Task<T> AddAsync(T entity)
    {
        await _dbSet.AddAsync(entity);
        await SaveChangesWithSqliteLockRetryAsync();
        return entity;
    }

    public virtual async Task UpdateAsync(T entity)
    {
        _dbSet.Update(entity);
        await SaveChangesWithSqliteLockRetryAsync();
    }

    public virtual async Task DeleteAsync(T entity)
    {
        _dbSet.Remove(entity);
        await SaveChangesWithSqliteLockRetryAsync();
    }

    public virtual async Task<int> CountAsync(Expression<Func<T, bool>>? predicate = null)
    {
        return predicate == null
            ? await _dbSet.CountAsync()
            : await _dbSet.CountAsync(predicate);
    }

    protected Task SaveChangesWithSqliteLockRetryAsync(CancellationToken cancellationToken = default) =>
        ExecuteUpdateWithSqliteLockRetryAsync(_context.SaveChangesAsync, cancellationToken);

    // 批量更新与普通保存共用 SQLite 写锁重试，取消请求时及时退出等待。
    protected static async Task<int> ExecuteUpdateWithSqliteLockRetryAsync(
        Func<CancellationToken, Task<int>> update, CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        var delayMs = 200;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await update(cancellationToken);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsSqliteLock(ex))
            {
                await Task.Delay(delayMs, cancellationToken);
                delayMs = Math.Min(delayMs * 2, 2000);
            }
        }
    }

    private static bool IsSqliteLock(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 5 or 6 }
                || current.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("database is busy", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
