using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Core.OnlineMedia.Services;

/// <summary>下载任务 / 下载缓存记录的 SQLite 存储。</summary>
public interface IOnlineTaskStore
{
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>所有任务（按 sort_order, created_at 排序）。includeRemoved=false 只返回仍在队列中的任务。</summary>
    Task<IReadOnlyList<DownloadTask>> GetTasksAsync(bool includeRemoved = false, CancellationToken ct = default);

    Task<DownloadTask?> GetTaskAsync(string id, CancellationToken ct = default);

    /// <summary>查找同一平台 + 同一远端视频 ID 的队列项（优先返回队列中的记录）。</summary>
    Task<DownloadTask?> FindByRemoteAsync(OnlinePlatform platform, string remoteId, CancellationToken ct = default);

    /// <summary>查找同一平台 + 同一远端视频 ID 的已完成记录（用于缓存命中判断，包括已移出队列的记录）。</summary>
    Task<DownloadTask?> FindCompletedByRemoteAsync(OnlinePlatform platform, string remoteId, CancellationToken ct = default);

    Task AddAsync(DownloadTask task, CancellationToken ct = default);
    Task UpdateAsync(DownloadTask task, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);

    Task<int> GetNextSortOrderAsync(CancellationToken ct = default);

    /// <summary>启动恢复：把上次滞留在「下载中」的任务标记为失败（可重试继续下载），绝不误判为完成。</summary>
    Task<int> RecoverInterruptedAsync(DateTimeOffset now, CancellationToken ct = default);
}
