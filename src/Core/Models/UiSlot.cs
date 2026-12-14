using System;
using System.Collections.Generic;
using HintChorus.Core.Enums;
using HintChorus.Core.Identity;
using HintChorus.Core.Interfaces;
using HintChorus.Core.Layout;
using HintChorus.Core.Utilities;
using HintChorus.Core.Virtualization;
using UnityEngine;

namespace HintChorus.Core.Models;

public sealed class UiSlot : IUiSlot
{
	private readonly List<HintEntry> _entries = new List<HintEntry>();

	private readonly object _gate = new object();

	private readonly int _maxEntries;

	private readonly float _maxDuration;

	private readonly HintOrigin _origin;

	public HintOrigin Origin => _origin;

	public UiId Id { get; }

	public UiSurface Surface => Id.Surface;

	public string SlotId => Id.ShortId;

	public string PluginId => Id.PluginId;

	public string DisplayName { get; set; }

	public byte Priority { get; set; }

	public bool ShowLabel { get; set; }

	/// <summary>
	/// <b>显式位置</b>(由 C# API <c>SetHintPosition</c> 写入, 属「自有写法」的编程通道)。
	/// <para><c>null</c> = 该信口未声明位置, 交由解析链推断:
	/// 文本标记 → 自带位置标签 → 名称目录(已收录/功能区) → 默认(底部自然堆叠)。</para>
	/// </summary>
	public HintPosition? ExplicitPosition { get; set; }

	/// <summary>上一次实际生效的位置(诊断用; 由合成器每帧写回)。</summary>
	public HintPosition ResolvedPosition { get; internal set; } = HintPosition.Default;

	/// <inheritdoc/>
	public HintPosition Position => ResolvedPosition;

	public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

	public long TotalReceived { get; private set; }

	public float LastPassedAt { get; set; }

	public string Member => Id.Member;

	public long Revision { get; private set; }

	/// <summary>提示类 UI 的全局最短保留时间(秒)。0=不限制。</summary>
	internal static float RetainFloor { get; set; }

	/// <summary>提示类 UI 的全局最长保留时间(秒)。</summary>
	internal static float RetainCeiling { get; set; } = float.MaxValue;

	public int EntryCount
	{
		get
		{
			lock (_gate)
			{
				return _entries.Count;
			}
		}
	}

	internal UiSlot(UiId id, string displayName, byte priority, bool showLabel, int maxEntries, float maxDuration, HintOrigin origin = HintOrigin.Attributed)
	{
		Id = id;
		DisplayName = displayName;
		Priority = priority;
		ShowLabel = showLabel;
		_maxEntries = Math.Max(1, maxEntries);
		_maxDuration = Math.Max(0.5f, maxDuration);
		_origin = origin;
	}

	/// <summary>
	/// <b>HC Virtual ID 写入入口</b>：插件调用真实 UI API 时，内容先进入虚拟层的异步同步队列，
	/// 调用方立即返回；主循环（40ms）再把排队内容落到本信口并合并渲染。
	/// </summary>
	internal void Push(string text, float now, float duration)
	{
		VirtualUiQueue.Enqueue(this, text, now, duration);
	}

	/// <summary>由 <see cref="VirtualUiQueue"/> 在同步点调用：真正写入本信口。</summary>
	internal void ApplyDeferredPush(string text, float now, float duration)
	{
		float num = Math.Min(Math.Max(duration, 0.5f), _maxDuration);
		if (Id.Surface == UiSurface.Hint)
		{
			// 新旧 UI 的最短/最长保留时间: 只作用于提示通道, 聊天/广播等易变内容仍按各自上限。
			if (RetainFloor > 0f && num < RetainFloor)
			{
				num = RetainFloor;
			}
			if (RetainCeiling > 0f && num > RetainCeiling)
			{
				num = RetainCeiling;
			}
		}
		// 富文本收尾: 外部插件常不写闭合标签, 颜色/字号会泄漏到后续文本与其它通道。
		text = RichTextGuard.EnsureClosed(text);
		lock (_gate)
		{
			TotalReceived++;
			LastActivityUtc = DateTime.UtcNow;
			for (int i = 0; i < _entries.Count; i++)
			{
				if (string.Equals(_entries[i].Text, text, StringComparison.Ordinal))
				{
					HintEntry hintEntry = _entries[i];
					hintEntry.ExpiresAt = now + num;
					hintEntry.Duration = num;
					_entries.RemoveAt(i);
					_entries.Add(hintEntry);
					Revision++;
					return;
				}
			}
			_entries.Add(new HintEntry(text, num, now + num, _origin, SlotId));
			while (_entries.Count > _maxEntries)
			{
				_entries.RemoveAt(0);
			}
			Revision++;
		}
	}

	internal void Prune(float now)
	{
		lock (_gate)
		{
			for (int num = _entries.Count - 1; num >= 0; num--)
			{
				if (_entries[num].IsExpired(now))
				{
					_entries.RemoveAt(num);
					Revision++;
				}
			}
		}
	}

	internal int AliveCount(float now)
	{
		lock (_gate)
		{
			int num = 0;
			for (int i = 0; i < _entries.Count; i++)
			{
				if (!_entries[i].IsExpired(now))
				{
					num++;
				}
			}
			return num;
		}
	}

	internal float MinRemaining(float now)
	{
		lock (_gate)
		{
			float num = float.MaxValue;
			for (int i = 0; i < _entries.Count; i++)
			{
				float num2 = _entries[i].Remaining(now);
				if (num2 < num)
				{
					num = num2;
				}
			}
			return (num == float.MaxValue) ? 0f : num;
		}
	}

	public string RenderText()
	{
		float time = Time.time;
		lock (_gate)
		{
			List<string> list = new List<string>(_entries.Count);
			for (int i = 0; i < _entries.Count; i++)
			{
				HintEntry hintEntry = _entries[i];
				if (!hintEntry.IsExpired(time))
				{
					list.Add(hintEntry.Text);
				}
			}
			if (list.Count == 0)
			{
				return string.Empty;
			}
			if (list.Count == 1)
			{
				return list[0];
			}
			return HintFormat.JoinLines(list);
		}
	}

	/// <summary>
	/// 按行给出仍然有效的条目文本(一条一行)。
	/// <para>固定行位排版必须"按行"计数: 若像 <see cref="RenderText"/> 那样把多条拼成一整块,
	/// 行数就不可控, 固定行位也就无从谈起。</para>
	/// </summary>
	internal void AppendAliveLines(List<string> buffer, float now)
	{
		lock (_gate)
		{
			for (int i = 0; i < _entries.Count; i++)
			{
				HintEntry hintEntry = _entries[i];
				if (!hintEntry.IsExpired(now))
				{
					buffer.Add(hintEntry.Text);
				}
			}
		}
	}

	/// <summary>该信口当前是否还有有效内容(固定行位用它决定这一行是内容还是空行)。</summary>
	internal bool HasAlive(float now)
	{
		lock (_gate)
		{
			for (int i = 0; i < _entries.Count; i++)
			{
				if (!_entries[i].IsExpired(now))
				{
					return true;
				}
			}
			return false;
		}
	}
}
