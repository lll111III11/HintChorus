using System;
using System.Collections.Generic;
using System.Threading;
using HintChorus.Core.Identity;
using HintChorus.Core.Models;

namespace HintChorus.Core.Virtualization;

/// <summary>
/// <b>HC Virtual ID 异步同步队列</b> —— 虚拟层的「异步同步」半部。
///
/// <para>插件调用 <c>SendHint</c> / <c>SendBroadcast</c> / 控制台 / CASSIE / 管理端聊天 / 命中标记时，
/// 看到的是真实 API 的返回值（调用成功、可以继续执行）；实际上写入被本队列接住，
/// 按调用点派生出的 HC Virtual ID 排队，由主循环（40ms）统一同步进各自信口并合并渲染。</para>
///
/// <para>这样调用方与渲染彻底解耦：插件卡顿、同一帧大量重发、多个插件同帧写入，
/// 都不会在调用栈里直接改动 UI 状态，也不会互相顶掉。</para>
/// </summary>
public static class VirtualUiQueue
{
    /// <summary>队列容量上限。超过后丢弃新写入并计数，避免异常插件把内存撑爆。</summary>
    public const int Capacity = 8192;

    private readonly struct DeferredWrite(UiSlot slot, string text, float now, float duration)
    {
        public readonly UiSlot Slot = slot;

        public readonly string Text = text;

        public readonly float Now = now;

        public readonly float Duration = duration;
    }

    private static readonly Queue<DeferredWrite> PendingWrites = new Queue<DeferredWrite>();

    private static readonly object Sync = new object();

    private static long _enqueued;

    private static long _synchronized;

    private static long _dropped;

    /// <summary>累计入队写入数。</summary>
    public static long TotalEnqueued => Interlocked.Read(ref _enqueued);

    /// <summary>累计已异步同步的写入数。</summary>
    public static long TotalSynchronized => Interlocked.Read(ref _synchronized);

    /// <summary>因队列打满被丢弃的写入数。</summary>
    public static long TotalDropped => Interlocked.Read(ref _dropped);

    /// <summary>当前仍在等待同步的写入数。</summary>
    public static int PendingCount
    {
        get
        {
            lock (Sync)
            {
                return PendingWrites.Count;
            }
        }
    }

    /// <summary>把一次 UI 写入交给虚拟层排队。调用方立即返回。</summary>
    internal static void Enqueue(UiSlot slot, string text, float now, float duration)
    {
        if (slot == null)
        {
            return;
        }
        lock (Sync)
        {
            if (PendingWrites.Count >= Capacity)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            PendingWrites.Enqueue(new DeferredWrite(slot, text, now, duration));
            Interlocked.Increment(ref _enqueued);
        }
    }

    /// <summary>在游戏主循环的同步点调用：把当前排队的写入落到各自信口。返回本次同步的条数。</summary>
    public static int Synchronize()
    {
        return Synchronize(UnityEngine.Time.time);
    }

    /// <summary>在游戏主循环的同步点调用：把当前排队的写入落到各自信口。返回本次同步的条数。</summary>
    public static int Synchronize(float now)
    {
        DeferredWrite[] batch;
        lock (Sync)
        {
            if (PendingWrites.Count == 0)
            {
                return 0;
            }
            batch = PendingWrites.ToArray();
            PendingWrites.Clear();
        }

        // 落到信口时不持有队列锁：避免与「入队→信口」路径形成锁序反转。
        foreach (DeferredWrite write in batch)
        {
            try
            {
                write.Slot.ApplyDeferredPush(write.Text, write.Now, write.Duration);
                Interlocked.Increment(ref _synchronized);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _dropped);
            }
        }
        return batch.Length;
    }

    /// <summary>清空尚未同步的写入（卸载 / 热重载时调用）。</summary>
    public static void Clear()
    {
        lock (Sync)
        {
            PendingWrites.Clear();
        }
    }

    /// <summary>诊断用一行摘要。</summary>
    public static string Describe()
    {
        return $"{HcVirtualId.Name}: pending={PendingCount}, synced={TotalSynchronized}, dropped={TotalDropped}";
    }
}
