using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HintChorus.Core.Enums;
using HintChorus.Core.Diagnostics;
using HintChorus.Core.HtmlUi;
using HintChorus.Core.Interfaces;
using HintChorus.Core.Layout;
using HintChorus.Core.Localization;
using HintChorus.Core.Models;
using HintChorus.Core.Transport;
using HintChorus.Core.Utilities;
using HintChorus.Core.Virtualization;
using Hints;
using LabApi.Features.Console;
using Logger = LabApi.Features.Console.Logger;
using LabApi.Features.Wrappers;
using MEC;
using Mirror;
using UnityEngine;

namespace HintChorus.Core.Broker;

public sealed class HintBroker : IHintBroker
{
	private sealed class PlayerState
	{
		public string LastText = string.Empty;

		public float NextSendAt;

		public float HoldUntil;

		public long LastSignature;

		public bool HasSignature;

		/// <summary>上一次真正下发的复合块时长(热应用/恢复诊断用)。</summary>
		public float LastDuration;

		/// <summary>下一次渲染强制重发, 跳过"内容未变跳过重发"与输入摘要快筛。</summary>
		public bool ForceNext;
	}

	private sealed class TransientHint
	{
		public required ReferenceHub Hub;

		public required string Text;

		public required float Until;

		public int TextHash;
	}

	private enum UnitKind : byte
	{
		Channel,
		Source,
		Slot
	}

	private readonly struct RenderUnit(byte priority, string moduleId, UnitKind kind, IHintChannel? channel, IHintTextSource? source, UiSlot? slot)
	{
		public byte Priority { get; } = priority;

		public string ModuleId { get; } = moduleId;

		public UnitKind Kind { get; } = kind;

		public IHintChannel? Channel { get; } = channel;

		public IHintTextSource? Source { get; } = source;

		public UiSlot? Slot { get; } = slot;
	}

	private sealed class HubComparer : IEqualityComparer<ReferenceHub>
	{
		public static readonly HubComparer Instance = new HubComparer();

		public bool Equals(ReferenceHub? x, ReferenceHub? y)
		{
			return x == y;
		}

		public int GetHashCode(ReferenceHub obj)
		{
			return RuntimeHelpers.GetHashCode(obj);
		}
	}

	private readonly Dictionary<string, HintChannel> _channels = new Dictionary<string, HintChannel>(StringComparer.OrdinalIgnoreCase);

	private readonly Dictionary<string, IHintTextSource> _sources = new Dictionary<string, IHintTextSource>(StringComparer.OrdinalIgnoreCase);

	private readonly LinkedList<TransientHint> _transients = new LinkedList<TransientHint>();

	private readonly Dictionary<ReferenceHub, PlayerState> _states = new Dictionary<ReferenceHub, PlayerState>(HubComparer.Instance);

	private readonly HashSet<Hint> _ownHints = new HashSet<Hint>();

	/// <summary>指定插件的 HTML/CSS 模板 → 游戏内 DisplayKit 元素 UI。</summary>
	private readonly HtmlUiRenderer _htmlUi = new HtmlUiRenderer();

	private readonly object _sync = new object();

	private List<RenderUnit>? _renderUnits;

	private long _unitsRevision = -1L;

	private long _channelRevision;

	private long _slotRevision = -1L;

	private CoroutineHandle _loop;

	private float _refresh = 0.75f;

	private float _leeway = 0.15f;

	private const float FastInterval = 0.04f;

	private const float MinSendDuration = 2.5f;

	private const float DefaultSendDuration = 2f;

	private readonly HashSet<ReferenceHub> _dirty = new HashSet<ReferenceHub>(HubComparer.Instance);

	private bool _dirtyAll;

	// ── 位置锁定(「一旦固定即锁定, 不允许挪动」的落地) ─────────────────────────
	/// <summary>
	/// 位置区 → 归属(插件)的<b>锁定顺序</b>。只增不改: 行号一旦分配就不再变动。
	/// <para>归属显式换了位置时会在新区追加取号, 旧区保留一个空位 —— 这样其它插件的行号不受影响。</para>
	/// </summary>
	private readonly Dictionary<HintPosition, List<string>> _regionOrder = new Dictionary<HintPosition, List<string>>();

	/// <summary>归属 → (锁定位置, 锁定行号)。</summary>
	private readonly Dictionary<string, (HintPosition Position, int Row)> _lockedRows =
		new Dictionary<string, (HintPosition, int)>(StringComparer.OrdinalIgnoreCase);

	private const ulong SignatureSeed = 14695981039346656037uL;

	public static HintBroker Instance { get; } = new HintBroker();

	public bool IsRunning { get; private set; }

	public bool Enabled { get; set; } = true;

	public bool DebugLog { get; set; }

	public long RenderTicks { get; private set; }

	public long HintsSent { get; private set; }

	public long TransientCount { get; private set; }

	public long SuppressedResends { get; private set; }

	public long InputSignatureSkips { get; private set; }

	public bool SuppressUnchangedResend { get; set; } = true;

	public bool InputSignatureEnabled { get; set; } = true;

	/// <summary>允许主动请求立即刷新(配置项 AllowActiveRefresh)。</summary>
	public bool AllowActiveRefresh { get; set; } = true;

	/// <summary>主动请求: 跳过收集窗口, 下一帧立即为所有玩家重新合成并下发一次。</summary>
	public bool ForceRefresh()
	{
		if (!IsRunning || !Enabled || !AllowActiveRefresh)
		{
			return false;
		}
		MarkDirty(null);
		return true;
	}

	// ── 排版(治"上下位置错位") ────────────────────────────────────────────────
	/// <summary>固定行位排版(默认开): 易变区固定行数 + 常驻区每个归属预留一行, 于是块高恒定、
	/// 任何 UI 的进出都不会推动别人。关掉退回紧凑排版(省屏, 但位置会随内容增减而变)。</summary>
	public bool FixedLayout { get; set; } = true;

	/// <summary>排版模式。
	/// <para><see cref="LayoutMode.Rows"/> (默认): 固定行位 —— 用空行占位, 位置绝对稳定, 代价是占屏。</para>
	/// <para><see cref="LayoutMode.Offsets"/>: 算偏移 —— 不给空行, 每行用 &lt;voffset&gt; 摆到自己的固定槽位;
	/// 思路取自 CC0 的 RueI("不是网格/行基, 而是算偏移")。不占屏, 位置同样稳定。</para>
	/// <para><see cref="LayoutMode.Compact"/>: 紧凑 —— 什么都不补, 最省屏, 但位置会随内容增减而变。</para></summary>
	public enum LayoutMode : byte
	{
		Compact = 0,
		Rows = 1,
		Offsets = 2
	}

	/// <summary>当前排版模式。</summary>
	public LayoutMode Layout { get; set; } = LayoutMode.Rows;

	private static int _layoutModeWarned;

	/// <summary>
	/// 容错解析 layout_mode。
	/// <para>刻意用字符串而不是枚举: 配置里的枚举一旦拼错, YamlDotNet 反序列化会抛异常,
	/// 而 LabAPI 的 TryLoadConfig 会把<b>整份配置</b>丢掉回落到全默认 —— 一个字母的笔误代价过大。
	/// 这里解析不了就退回默认并告警, 其余配置照常生效。</para>
	/// </summary>
	public static LayoutMode ParseLayoutMode(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return LayoutMode.Rows;
		}
		switch (value.Trim().ToLowerInvariant())
		{
		case "rows":
		case "row":
		case "fixed":
			return LayoutMode.Rows;
		case "offsets":
		case "offset":
		case "voffset":
			return LayoutMode.Offsets;
		case "compact":
		case "none":
			return LayoutMode.Compact;
		default:
			if (System.Threading.Interlocked.Increment(ref _layoutModeWarned) == 1)
			{
				Logger.Warn(Lang.Format("broker.layoutUnknown", value));
			}
			return LayoutMode.Rows;
		}
	}

	/// <summary>偏移模式下的"一行高度"(voffset 单位, 与 RueI 的坐标同一量级: 整屏约 2140)。</summary>
	public float OffsetRowHeight { get; set; } = 40f;

	/// <summary>偏移模式下的方向。若整体朝反方向偏, 改成 -1。</summary>
	public float OffsetSign { get; set; } = 1f;

	/// <summary>偏移模式下量宽度用的字号(游戏提示默认约 20)。</summary>
	public float OffsetFontSize { get; set; } = 20f;

	/// <summary>
	/// <b>不自动避让</b>(默认开): 每个归属首次出现时锁定行号, 新 UI 出现/消失都不会推动
	/// 已经显示在屏幕上的旧 UI; 关掉退回"按当前内容自然堆叠"的旧行为。
	/// </summary>
	public bool LockSlotPositions { get; set; } = true;

	/// <summary>易变区行数(一次性提示 + 吸收进来的原生提示)。多了丢最老的, 少了补空行。</summary>
	public int VolatileRows { get; set; } = 3;

	/// <summary>同一个归属(插件/模块)最多占几行。1 = 与旧行为相当但顺序稳定; 0 = 不限。</summary>
	public int RowsPerPlugin { get; set; } = 1;

	/// <summary>常驻区最多预留几行空位(只限制"补空行"的数量, 有内容的行永远不丢)。</summary>
	public int PersistentRowsMax { get; set; } = 8;

	// ── 位置(功能区 ①②③: 兼容原有写法 / 自有写法 / 自动排版) ─────────────────────

	/// <summary>
	/// <b>兼容原有写法</b>(默认开): 插件文本里已自带位置标签
	/// (<c>&lt;voffset&gt;</c> / <c>&lt;pos&gt;</c> / <c>&lt;align&gt;</c> / <c>&lt;line-height&gt;</c> 等)时,
	/// 判定为「插件自己摆了位」—— 原样放行, 本底层<b>不</b>再加 voffset、不重排。
	/// <para>关掉则一律并入底部自然堆叠(与旧行为一致)。</para>
	/// </summary>
	public bool HonorPluginPositionSyntax { get; set; } = true;

	/// <summary>
	/// <b>自动排版</b>(默认开): 未显式声明位置、也没有自带位置标签的插件,
	/// 按<b>插件名</b>查「已收录表」与「功能区关键词」推断落点
	/// (例: <c>exp</c> / <c>level</c> / <c>rank</c> → 屏幕中部、再往下 90)。
	/// <para>关掉则一律留在默认底部区。</para>
	/// </summary>
	public bool AutoLayoutByPluginName { get; set; } = true;

	/// <summary>
	/// <b>自有写法标记</b>(默认开): 识别并从文本里剥离 <c>{{hc:pos=...}}</c> 标记。
	/// 关掉时标记会原样显示(仅用于排障对照)。
	/// </summary>
	public bool EnablePositionMarkers { get; set; } = true;

	/// <summary>
	/// <b>屏幕高度</b>(voffset 单位; 参考: 整屏约 2140)。
	/// <para>决定"中部 / 顶部"锚点换算成多大的 voffset; 不同分辨率与宽高比下可微调。</para>
	/// </summary>
	public float ScreenHeightUnits { get; set; } = 2140f;

	public int TrackedPlayers
	{
		get
		{
			lock (_sync)
			{
				return _states.Count;
			}
		}
	}

	public IReadOnlyCollection<IHintChannel> Channels
	{
		get
		{
			lock (_sync)
			{
				EnsureRenderUnitsLocked();
				return (from u in _renderUnits
					where u.Kind == UnitKind.Channel
					select u.Channel).ToArray();
			}
		}
	}

	public IReadOnlyCollection<IHintTextSource> Sources
	{
		get
		{
			lock (_sync)
			{
				EnsureRenderUnitsLocked();
				return (from u in _renderUnits
					where u.Kind == UnitKind.Source
					select u.Source).ToArray();
			}
		}
	}

	public IReadOnlyList<IUiSlot> AttributedSlots => UiSlotRegistry.Snapshot(UiSurface.Hint);

	private HintBroker()
	{
	}

	public void Start(float refreshInterval = 0.75f, float resendLeeway = 0.15f)
	{
		//IL_0058: Unknown result type (might be due to invalid IL or missing references)
		//IL_005d: Unknown result type (might be due to invalid IL or missing references)
		lock (_sync)
		{
			if (IsRunning)
			{
				return;
			}
			IsRunning = true;
			_refresh = Mathf.Max(0.05f, refreshInterval);
			_leeway = Mathf.Max(0f, resendLeeway);
		}
		_loop = Timing.RunCoroutine(LoopRoutine(), (Segment)0);
		StartupLog.Info(Lang.Format("broker.started", _refresh));
	}

	public void Stop()
	{
		//IL_002e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0033: Unknown result type (might be due to invalid IL or missing references)
		lock (_sync)
		{
			if (!IsRunning)
			{
				return;
			}
			IsRunning = false;
			Timing.KillCoroutines(new CoroutineHandle[1] { _loop });
			_channels.Clear();
			_sources.Clear();
			_transients.Clear();
			_states.Clear();
			_ownHints.Clear();
			_dirty.Clear();
			_dirtyAll = false;
			_renderUnits = null;
			_unitsRevision = -1L;
			_channelRevision = 0L;
			_slotRevision = -1L;
			// 位置锁定状态随渲染核心一起复位(下次 Start 时重新分配行号)
			_regionOrder.Clear();
			_lockedRows.Clear();
		}
		StartupLog.Info(Lang.Get("broker.stopped"));
	}

	public void ReSort()
	{
		lock (_sync)
		{
			_channelRevision++;
			EnsureRenderUnitsLocked();
		}
		MarkDirty();
	}

	public void HoldSlot(ReferenceHub? hub, float seconds)
	{
		if (hub == null || seconds <= 0f)
		{
			return;
		}
		float num = Time.time + seconds;
		lock (_sync)
		{
			if (!_states.TryGetValue(hub, out PlayerState value))
			{
				value = new PlayerState();
				_states.Add(hub, value);
			}
			if (num > value.HoldUntil)
			{
				value.HoldUntil = num;
			}
			value.LastText = string.Empty;
			value.NextSendAt = 0f;
			value.LastSignature = 0L;
			value.HasSignature = false;
		}
	}

	public bool IsHolding(ReferenceHub hub)
	{
		if (hub == null)
		{
			return false;
		}
		lock (_sync)
		{
			PlayerState value;
			return _states.TryGetValue(hub, out value) && Time.time < value.HoldUntil;
		}
	}

	public void MarkDirty(ReferenceHub? hub = null)
	{
		lock (_sync)
		{
			if (hub == null)
			{
				_dirtyAll = true;
			}
			else
			{
				_dirty.Add(hub);
			}
		}
	}

	/// <summary>
	/// <b>强制重发</b>某个玩家: 跳过"内容未变跳过重发"与输入摘要快筛, 下一轮立刻把复合块重新盖回去。
	/// <para>用于强接管: 别的插件抢先把提示口占掉时, 不等续期, 立即重新下发。</para>
	/// </summary>
	public void ForceResend(ReferenceHub? hub)
	{
		if (hub == null)
		{
			return;
		}
		lock (_sync)
		{
			if (!_states.TryGetValue(hub, out PlayerState state))
			{
				state = new PlayerState();
				_states.Add(hub, state);
			}
			state.ForceNext = true;
			state.NextSendAt = 0f;
			state.LastSignature = 0L;
			state.HasSignature = false;
			_dirty.Add(hub);
		}
	}

	/// <summary>取某个玩家上一次真正下发的复合块(诊断/命令用)。</summary>
	public bool TryGetLastComposed(ReferenceHub? hub, out string text, out float duration)
	{
		text = string.Empty;
		duration = 0f;
		if (hub == null)
		{
			return false;
		}
		lock (_sync)
		{
			if (_states.TryGetValue(hub, out PlayerState state) && !string.IsNullOrEmpty(state.LastText))
			{
				text = state.LastText;
				duration = state.LastDuration;
				return true;
			}
		}
		return false;
	}

	public bool RegisterChannel(HintChannel channel)
	{
		if (channel == null)
		{
			throw new ArgumentNullException("channel");
		}
		lock (_sync)
		{
			if (_channels.ContainsKey(channel.ModuleId) || _sources.ContainsKey(channel.ModuleId))
			{
				Logger.Warn(Lang.Format("broker.channelExists", channel.ModuleId));
				return false;
			}
			_channels.Add(channel.ModuleId, channel);
			_channelRevision++;
		}
		MarkDirty();
		StartupLog.Info(Lang.Format("broker.channelRegistered", channel.ModuleId));
		return true;
	}

	public HintChannel? RegisterChannel(string moduleId, string displayName, string text, float duration, byte priority)
	{
		HintChannel hintChannel = new HintChannel(moduleId, displayName, text, duration, priority);
		if (!RegisterChannel(hintChannel))
		{
			return null;
		}
		return hintChannel;
	}

	public bool UnregisterChannel(string moduleId)
	{
		lock (_sync)
		{
			if (!_channels.Remove(moduleId))
			{
				return false;
			}
			_channelRevision++;
		}
		MarkDirty();
		StartupLog.Info(Lang.Format("broker.channelUnloaded", moduleId));
		return true;
	}

	public bool TryGetChannel(string moduleId, out HintChannel channel)
	{
		lock (_sync)
		{
			return _channels.TryGetValue(moduleId, out channel);
		}
	}

	public bool RegisterSource(IHintTextSource source)
	{
		if (source == null)
		{
			throw new ArgumentNullException("source");
		}
		lock (_sync)
		{
			if (_channels.ContainsKey(source.ModuleId) || _sources.ContainsKey(source.ModuleId))
			{
				Logger.Warn(Lang.Format("broker.sourceExists", source.ModuleId));
				return false;
			}
			_sources.Add(source.ModuleId, source);
			_channelRevision++;
		}
		MarkDirty();
		StartupLog.Info(Lang.Format("broker.sourceRegistered", source.ModuleId));
		return true;
	}

	public bool UnregisterSource(string moduleId)
	{
		lock (_sync)
		{
			if (!_sources.Remove(moduleId))
			{
				return false;
			}
			_channelRevision++;
		}
		MarkDirty();
		StartupLog.Info(Lang.Format("broker.sourceUnloaded", moduleId));
		return true;
	}

	public void ShowTransient(ReferenceHub hub, string text, float duration = 3f)
	{
		if (hub != null && !string.IsNullOrEmpty(text))
		{
			lock (_sync)
			{
				_transients.AddLast(new TransientHint
				{
					Hub = hub,
					Text = text,
					Until = Time.time + Mathf.Max(0.5f, duration),
					TextHash = text.GetHashCode()
				});
				TransientCount++;
			}
			MarkDirty(hub);
		}
	}

	public void ClearTransients(ReferenceHub hub)
	{
		if (hub == null)
		{
			return;
		}
		lock (_sync)
		{
			LinkedListNode<TransientHint> linkedListNode = _transients.First;
			while (linkedListNode != null)
			{
				LinkedListNode<TransientHint> next = linkedListNode.Next;
				if (linkedListNode.Value.Hub == hub)
				{
					_transients.Remove(linkedListNode);
				}
				linkedListNode = next;
			}
			if (_states.TryGetValue(hub, out PlayerState value))
			{
				_states.Remove(hub);
				value.LastText = string.Empty;
			}
		}
		MarkDirty(hub);
	}

	public void ClearAllTransients()
	{
		lock (_sync)
		{
			_transients.Clear();
		}
		MarkDirty();
	}

	internal bool IsOwnMergedHint(Hint hint)
	{
		lock (_sync)
		{
			return hint != null && _ownHints.Contains(hint);
		}
	}

	private void Tick(bool full)
	{
		if (!Enabled)
		{
			return;
		}
		float time = Time.time;
		// HC Virtual ID 异步同步点：插件调用真实 UI API 时只入队，这里统一落到各自信口，
		// 再走下面的合并渲染 —— 调用方已在入队后立即返回。
		VirtualUiQueue.Synchronize(time);
		if (full)
		{
			try
			{
				List<ReferenceHub> alive = new List<ReferenceHub>();
				foreach (Player player in Player.ReadyList)
				{
					if (player != null && player.ReferenceHub != null)
					{
						alive.Add(player.ReferenceHub);
					}
				}
				HintTakeover.Prune(alive);
				_htmlUi.Prune(alive);
			}
			catch (Exception)
			{
			}
		}
		RenderUnit[] units;
		TransientHint[] transients;
		bool dirtyAll;
		lock (_sync)
		{
			RenderTicks++;
			TryStep(PruneTransientsLocked, "PruneTransientsLocked");
			TryStep(PruneStatesLocked, "PruneStatesLocked");
			TryStep(EnsureRenderUnitsLocked, "EnsureRenderUnitsLocked");
			units = ((_renderUnits == null) ? Array.Empty<RenderUnit>() : _renderUnits.ToArray());
			List<TransientHint> list = new List<TransientHint>();
			foreach (TransientHint transient in _transients)
			{
				if (transient.Hub != (ReferenceHub)null)
				{
					list.Add(transient);
				}
			}
			transients = list.ToArray();
			dirtyAll = _dirtyAll;
			_dirtyAll = false;
		}
		ReferenceHub[] array2;
		if (full | dirtyAll)
		{
			List<ReferenceHub> list2 = new List<ReferenceHub>();
			Player[] array = Player.ReadyList.ToArray();
			foreach (Player val in array)
			{
				if (((val != null) ? val.ReferenceHub : null) != (ReferenceHub)null)
				{
					list2.Add(val.ReferenceHub);
				}
			}
			lock (_sync)
			{
				_dirty.Clear();
			}
			array2 = list2.ToArray();
		}
		else
		{
			lock (_sync)
			{
				array2 = _dirty.ToArray();
				_dirty.Clear();
			}
		}
		ReferenceHub[] array3 = array2;
		foreach (ReferenceHub val2 in array3)
		{
			if (val2 != null)
			{
				try
				{
					RenderPlayer(val2, units, transients, time);
				}
				catch (Exception ex)
				{
					Logger.Error(Lang.Format("broker.playerRenderError", ex));
					UiLog.Report("RenderPlayer", ex);
				}
			}
		}
	}

	private static void TryStep(Action step, string name)
	{
		try
		{
			step();
		}
		catch (Exception arg)
		{
			Logger.Error(Lang.Format("broker.refreshStepError", name, arg));
		}
	}

	private void RenderPlayer(ReferenceHub hub, RenderUnit[] units, TransientHint[] transients, float now)
	{
		if (IsHolding(hub))
		{
			return;
		}
		bool force;
		lock (_sync)
		{
			force = _states.TryGetValue(hub, out PlayerState forced) && forced.ForceNext;
			if (force)
			{
				forced.ForceNext = false;
			}
		}
		long num = 0L;
		if (InputSignatureEnabled && !force)
		{
			num = ComputeInputSignature(hub, units, transients);
			lock (_sync)
			{
				if (_states.TryGetValue(hub, out PlayerState value) && value.HasSignature && value.LastSignature == num && (value.LastText.Length == 0 || now < value.NextSendAt))
				{
					InputSignatureSkips++;
					return;
				}
			}
		}
		if (!TryCompose(hub, units, transients, out string composite, out float duration))
		{
			bool flag;
			lock (_sync)
			{
				if (!_states.TryGetValue(hub, out PlayerState value2))
				{
					value2 = new PlayerState();
					_states.Add(hub, value2);
				}
				flag = value2.LastText.Length > 0;
				if (flag)
				{
					value2.LastText = string.Empty;
					value2.NextSendAt = 0f;
				}
				if (InputSignatureEnabled)
				{
					value2.LastSignature = num;
					value2.HasSignature = true;
				}
			}
			if (flag)
			{
				ShowMerged(hub, string.Empty, 0.5f);
			}
			return;
		}
		lock (_sync)
		{
			if (!_states.TryGetValue(hub, out PlayerState value3))
			{
				value3 = new PlayerState();
				_states.Add(hub, value3);
			}
			if (SuppressUnchangedResend && !force && value3.LastText == composite && now < value3.NextSendAt)
			{
				SuppressedResends++;
				if (InputSignatureEnabled)
				{
					value3.LastSignature = num;
					value3.HasSignature = true;
				}
				return;
			}
			value3.LastText = composite;
			value3.LastDuration = duration;
			value3.NextSendAt = now + Mathf.Max(0.5f, duration - _leeway);
			if (InputSignatureEnabled)
			{
				value3.LastSignature = num;
				value3.HasSignature = true;
			}
			if (DebugLog)
			{
				Logger.Debug((object)string.Format("[HintChorus→#{0}] {1}", ((NetworkBehaviour)hub).netId, composite.Replace("\n", " | ")), true);
			}
		}
		ShowMerged(hub, composite, duration);
		UiLog.PlayerRender(hub, composite);
	}

	private static ulong Mix(ulong hash, long value)
	{
		return (hash ^ (ulong)value) * 1099511628211L;
	}

	private static long ComputeInputSignature(ReferenceHub hub, RenderUnit[] units, TransientHint[] transients)
	{
		float time = Time.time;
		ulong num = 14695981039346656037uL;
		for (int i = 0; i < units.Length; i++)
		{
			RenderUnit renderUnit = units[i];
			num = Mix(num, (long)renderUnit.Kind);
			switch (renderUnit.Kind)
			{
			case UnitKind.Channel:
			{
				IHintChannel channel = renderUnit.Channel;
				if (!channel.Enabled)
				{
					num = Mix(num, 1L);
					break;
				}
				if (channel.ReceiverFilter != null && !SafeFilter(channel.ReceiverFilter, channel.ModuleId, hub))
				{
					num = Mix(num, 2L);
					break;
				}
				if (string.IsNullOrEmpty(channel.Text))
				{
					num = Mix(num, 3L);
					break;
				}
				num = Mix(num, (channel is HintChannel hintChannel) ? hintChannel.TextRevision : 0);
				num = Mix(num, channel.ShowLabel ? 1 : 0);
				num = Mix(num, (long)channel.Alignment);
				num = Mix(num, channel.Duration.GetHashCode());
				break;
			}
			case UnitKind.Slot:
			{
				UiSlot slot = renderUnit.Slot;
				num = Mix(num, slot.Revision);
				num = Mix(num, slot.AliveCount(time));
				num = Mix(num, slot.ShowLabel ? 1 : 0);
				num = Mix(num, slot.DisplayName.GetHashCode());
				break;
			}
			case UnitKind.Source:
			{
				IHintTextSource source = renderUnit.Source;
				bool flag = false;
				string text = string.Empty;
				try
				{
					flag = source.TryGetText(hub, out text) && !string.IsNullOrEmpty(text);
				}
				catch (Exception)
				{
					flag = false;
				}
				num = Mix(num, flag ? 1 : 0);
				if (flag)
				{
					num = Mix(num, text.Length);
					num = Mix(num, text.GetHashCode());
				}
				break;
			}
			}
		}
		foreach (TransientHint transientHint in transients)
		{
			if (!(transientHint.Hub != hub))
			{
				num = Mix(num, transientHint.TextHash);
				num = Mix(num, transientHint.Until.GetHashCode());
			}
		}
		return (long)num;
	}

	/// <summary>一个"归属"(插件或模块)在当前这一帧要占的行。</summary>
	private sealed class OwnerBucket
	{
		public required string Owner;

		/// <summary>该归属在 units 里的单元数 —— 预留行数按它算, 才能做到"块高只跟单元数有关, 跟有没有内容无关"。</summary>
		public int Units;

		public readonly List<string> Lines = new List<string>();

		/// <summary>该归属解析出的屏幕位置(默认 = 底部中央自然堆叠)。</summary>
		public HintPosition Position = HintPosition.Default;

		/// <summary>该归属的<b>锁定行号</b>(首次出现时分配, 之后不再变动)。</summary>
		public int FixedRow;

		/// <summary>该归属已被 HTML UI 接管（改走 DisplayKit，不进入 TMP 合并文本）。</summary>
		public bool HtmlRouted;
	}

	/// <summary>
	/// 把当前所有贡献者合成为"一条"提示文本。
	///
	/// <para><b>排版分两层, 高度恒定:</b></para>
	/// <list type="number">
	///   <item><b>易变区</b>(一次性提示 + 吸收进来的原生提示): 固定 <see cref="VolatileRows"/> 行,
	///     不足补空行、超了丢最老的。它们来去再频繁也不会改变块高。</item>
	///   <item><b>常驻区</b>(注册的通道 / 文本源 / 自动归因信口): 每个"归属"预留一行,
	///     没有内容时输出<b>空行</b> —— 这样各归属之间的相对行位永远不变。</item>
	/// </list>
	///
	/// <para><b>为什么必须固定行位:</b> 游戏只给一个提示口, 所有 UI 被拼成一个文本块。
	/// 只要块内行数变了, 整块的位置就跟着变 —— 这就是"装很多插件之后上下位置错位"的根因。
	/// 固定高度后, 一次性提示 / 原生提示的进出只影响易变区内部, 动不到常驻区一行。</para>
	///
	/// <para>各归属取哪一行, 一律按 <c>units</c> 的稳定顺序(优先级 → ModuleId)取,
	/// <b>不再</b>按"最近活跃"取 —— 按活跃时间取会让同一插件的内容在两条之间来回跳。</para>
	/// </summary>
	private bool TryCompose(ReferenceHub hub, RenderUnit[] units, TransientHint[] transients, out string composite, out float duration)
	{
		composite = string.Empty;
		duration = 2f;
		float now = Time.time;
		float minRemaining = float.MaxValue;
		bool anyContent = false;

		List<string> nativeLines = new List<string>();
		List<OwnerBucket> owners = new List<OwnerBucket>();
		Dictionary<string, OwnerBucket> byOwner = new Dictionary<string, OwnerBucket>(StringComparer.OrdinalIgnoreCase);
		List<string> scratch = new List<string>();

		// 让一个归属"占位"(即使这一帧没有内容, 也要给它留一行, 位置才稳定)
		OwnerBucket TouchOwner(string owner)
		{
			// 归属名理论上不该为空, 但第三方传进来的 ModuleId 什么都可能有;
			// 一旦为空, Dictionary.TryGetValue(null) 会抛 ArgumentNullException。
			if (string.IsNullOrEmpty(owner))
			{
				owner = Lang.Get("broker.unnamed");
			}
			if (!byOwner.TryGetValue(owner, out OwnerBucket bucket))
			{
				bucket = new OwnerBucket { Owner = owner };
				byOwner[owner] = bucket;
				owners.Add(bucket);
			}
			bucket.Units++;
			return bucket;
		}

		void AddLine(OwnerBucket bucket, string text, float remaining)
		{
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			anyContent = true;
			if (remaining < minRemaining)
			{
				minRemaining = remaining;
			}
			bucket.Lines.Add(text);
		}

		foreach (RenderUnit renderUnit in units)
		{
			switch (renderUnit.Kind)
			{
			case UnitKind.Channel:
			{
				IHintChannel channel = renderUnit.Channel;
				if (channel == null)
				{
					break;
				}
				OwnerBucket bucket = TouchOwner(channel.ModuleId);
				if (!channel.Enabled || string.IsNullOrEmpty(channel.Text))
				{
					break;
				}
				if (channel.ReceiverFilter != null && !SafeFilter(channel.ReceiverFilter, channel.ModuleId, hub))
				{
					break;
				}
				AddLine(bucket, HintFormat.Line(channel.DisplayName, channel.ShowLabel, channel.Text, channel.Alignment), channel.Duration);
				break;
			}
			case UnitKind.Source:
			{
				IHintTextSource source = renderUnit.Source;
				if (source == null)
				{
					break;
				}
				OwnerBucket bucket = TouchOwner(source.ModuleId);
				string text;
				try
				{
					if (!source.TryGetText(hub, out text) || string.IsNullOrEmpty(text))
					{
						break;
					}
				}
				catch (Exception arg)
				{
					Logger.Error(Lang.Format("broker.sourceError", source.ModuleId, arg));
					break;
				}
				AddLine(bucket, HintFormat.Line(source.DisplayName, showLabel: true, text, HintAlignment.Left), 2f);
				break;
			}
			case UnitKind.Slot:
			{
				UiSlot slot = renderUnit.Slot;
				if (slot == null)
				{
					break;
				}
				OwnerBucket bucket = TouchOwner(slot.PluginId);
				if (!slot.HasAlive(now))
				{
					break;
				}
				float remaining = slot.MinRemaining(now);
				scratch.Clear();
				slot.AppendAliveLines(scratch, now);
				if (scratch.Count == 0)
				{
					break;
				}

				// 位置解析: 自有标记 → 自带标签 → 名称目录 → 默认; 并据此决定水平对齐。
				// (解析只在本帧发生一次, 且 Catalog 命中即返回, 不构成热路径负担。)
				HintPosition position = ResolveSlotPosition(slot, scratch);
				bucket.Position = position;
				slot.ResolvedPosition = position;
				// 对齐由位置自身决定: 自定位 → 沿用插件自己的; 显式 align= → 用它;
				// 默认位置 → Left(保持旧观感); 其余 → 由锚点列推导。
				HintAlignment alignment = position.ResolveAlign(HintAlignment.Left);

				if (slot.Origin == HintOrigin.Native)
				{
					// 原生提示是"会来会去"的, 归入易变区(否则一条弹药上限提示就会把常驻区顶得上下跳)
					foreach (string raw in scratch)
					{
						string line = NormalizeLine(raw);
						if (!string.IsNullOrEmpty(line))
						{
							anyContent = true;
							if (remaining < minRemaining)
							{
								minRemaining = remaining;
							}
							nativeLines.Add(HintFormat.Line(slot.DisplayName, slot.ShowLabel, line, HintAlignment.Left));
						}
					}
					break;
				}
				foreach (string raw in scratch)
				{
					string line = NormalizeLine(raw);
					if (!string.IsNullOrEmpty(line))
					{
						AddLine(bucket, HintFormat.Line(slot.DisplayName, slot.ShowLabel, line, alignment), remaining);
					}
				}
				break;
			}
			}
		}

		// ── 一次性提示 ──
		List<string> transientLines = new List<string>();
		foreach (TransientHint transient in transients)
		{
			if ((object)transient.Hub != hub)
			{
				continue;
			}
			float left = transient.Until - now;
			if (left < minRemaining)
			{
				minRemaining = left;
			}
			transientLines.Add(transient.Text);
			anyContent = true;
		}
		// ── 装配最终行列表(行装配是纯函数, 可离线验证"块高恒定") ──
		// ── HTML UI 接管：范围内插件的行交给 DisplayKit 元素 UI，不再进入原生 TMP 提示块 ──
		Dictionary<string, List<string>>? htmlOwners = null;
		if (_htmlUi.HasBindings && owners.Count > 0)
		{
			for (int hi = owners.Count - 1; hi >= 0; hi--)
			{
				OwnerBucket bucket = owners[hi];
				if (bucket.Lines.Count == 0 || !_htmlUi.IsRouted(bucket.Owner)) continue;
				if (htmlOwners == null) htmlOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
				htmlOwners[bucket.Owner] = new List<string>(bucket.Lines);
				bucket.HtmlRouted = true;
				owners.RemoveAt(hi);
			}
		}
		if (_htmlUi.HasBindings)
		{
			_htmlUi.Render(hub, htmlOwners);
		}
		anyContent = false;
		foreach (OwnerBucket bucket in owners)
		{
			if (bucket.Lines.Count > 0) { anyContent = true; break; }
		}
		if (!anyContent && (nativeLines.Count > 0 || transientLines.Count > 0)) anyContent = true;
		if (!anyContent)
		{
			return false;
		}

		// 位置分区: 底部档必须最后输出(提示块底部锚定 —— 只有最后的行才贴着屏幕底),
		// 其余档位先输出, 靠行级 <voffset> 被"拉"到各自的绝对位置。
		bool padRows = (Layout != LayoutMode.Compact);
		List<LayoutRow> rows = BuildRowsByPosition(owners, nativeLines, transientLines, padRows, out bool groupAny);
		anyContent |= groupAny;
		if (!anyContent)
		{
			return false;
		}

		// 详细 UI 日志(默认关): 记录每个插件这一帧落在哪个屏幕位置、每行显示什么。
		// 只有配置里显式打开 EnableDetailedUiLog 才会走到这里。
		if (UiLog.Detailed)
		{
			LogLayout(owners, nativeLines, transientLines);
		}

		if (HasPositionedRows(rows) || LockSlotPositions)
		{
			composite = ComposePositionedBlock(rows, ScreenHeightUnits, OffsetRowHeight, OffsetSign, MeasureVisualRows, LockSlotPositions);
		}
		else if (Layout == LayoutMode.Offsets)
		{
			composite = ComposeOffsetBlock(rows, OffsetRowHeight, OffsetSign, MeasureVisualRows);
		}
		else
		{
			List<string> lines = new List<string>(rows.Count);
			foreach (LayoutRow row in rows)
			{
				lines.Add(row.Text);
			}
			composite = HintFormat.JoinLines(lines);
		}
		duration = ((minRemaining == float.MaxValue) ? 2f : Mathf.Max(minRemaining, 2.5f));
		return true;
	}

	/// <summary>
	/// 详细 UI 日志 · 把这一帧各归属的落点与内容写出去(带节流, 同一归属 2 秒最多一条)。
	/// <para>只在 <c>EnableDetailedUiLog</c> 打开时调用, 默认路径完全不经过这里。</para>
	/// </summary>
	private static void LogLayout(List<OwnerBucket> owners, List<string> nativeLines, List<string> transientLines)
	{
		foreach (OwnerBucket bucket in owners)
		{
			if (bucket.Lines.Count > 0)
			{
				UiLog.Layout(bucket.Owner, bucket.Position.ToString(), bucket.Lines);
			}
		}
		if (nativeLines.Count > 0)
		{
			UiLog.Layout(HintFallback.NativeOwner, "volatile", nativeLines);
		}
		if (transientLines.Count > 0)
		{
			UiLog.Layout("一次性提示", "volatile", transientLines);
		}
	}

	/// <summary>空调色板: <see cref="BuildRows"/> 在无易变区时用它占位(不会被修改)。</summary>
	private static readonly List<string> EmptyLines = new List<string>();

	/// <summary>
	/// <b>解析一个信口的屏幕位置</b>。优先级(高 → 低):
	/// <list type="number">
	///   <item><b>显式</b>: C# API 写入的 <see cref="UiSlot.ExplicitPosition"/>;</item>
	///   <item><b>自有写法标记</b>: 文本里的 <c>{{hc:pos=...}}</c>(<see cref="EnablePositionMarkers"/>);</item>
	///   <item><b>兼容原有写法</b>: 插件自带位置标签 → <see cref="HintPosition.SelfPositioned"/> 原样放行
	///     (<see cref="HonorPluginPositionSyntax"/>);</item>
	///   <item><b>自动排版</b>: 按插件名查目录(<see cref="AutoLayoutByPluginName"/>);</item>
	///   <item><b>默认</b>: 底部中央自然堆叠。</item>
	/// </list>
	/// </summary>
	private HintPosition ResolveSlotPosition(UiSlot slot, List<string> lines)
	{
		if (slot.ExplicitPosition.HasValue)
		{
			return slot.ExplicitPosition.Value;
		}

		if (EnablePositionMarkers)
		{
			HintPosition? marked = null;
			for (int i = 0; i < lines.Count; i++)
			{
				string line = lines[i];
				if (!string.IsNullOrEmpty(line) && PositionSyntax.HasMarker(line))
				{
					PositionSyntax.StripMarkers(line, out HintPosition? parsed);
					if (parsed.HasValue)
					{
						marked = parsed;
					}
				}
			}
			if (marked.HasValue)
			{
				return marked.Value;
			}
		}

		if (HonorPluginPositionSyntax)
		{
			for (int i = 0; i < lines.Count; i++)
			{
				if (PositionSyntax.HasForeignPositionTags(lines[i]))
				{
					// 插件已经自己摆好位 → 原样放行, 本底层绝不叠加 voffset
					return HintPosition.SelfPositioned;
				}
			}
		}

		if (AutoLayoutByPluginName
			&& PluginPositionCatalog.TryResolve(slot.PluginId, slot.DisplayName, out HintPosition inferred))
		{
			return inferred;
		}

		return HintPosition.Default;
	}

	/// <summary>剥掉自有写法标记(可在配置里关闭, 便于排障时看到标记本身)。</summary>
	private string NormalizeLine(string? raw)
	{
		if (string.IsNullOrEmpty(raw))
		{
			return raw ?? string.Empty;
		}
		return EnablePositionMarkers ? PositionSyntax.StripMarkers(raw, out _) : raw;
	}

	/// <summary>
	/// <b>按位置分区装配行</b>。
	/// <para>先输出 中 / 顶 区(各区独立换算绝对位置), 最后输出<b>底部区</b>
	/// (易变区 + 所有底部锚定与自定位归属)。底部区排在末尾, 其自然堆叠与旧版逐一对应 ——
	/// 因此"全部默认位置"时输出与旧版<b>完全一致</b>。</para>
	/// </summary>
	private List<LayoutRow> BuildRowsByPosition(
		List<OwnerBucket> owners, List<string> nativeLines, List<string> transientLines,
		bool padRows, out bool anyContent)
	{
		anyContent = false;
		List<LayoutRow> rows = new List<LayoutRow>();

		List<OwnerBucket> bottomOwners = new List<OwnerBucket>();
		Dictionary<HintPosition, List<OwnerBucket>> regions = new Dictionary<HintPosition, List<OwnerBucket>>();

		foreach (OwnerBucket bucket in owners)
		{
			HintPosition position = bucket.Position;

			// 位置锁定: 首次出现时分配固定行号, 之后永不重排。
			bucket.FixedRow = EnsureLockedRow(bucket.Owner, position);

			if (position.IsBottomAnchored || position.IsSelfPositioned)
			{
				bottomOwners.Add(bucket);
				continue;
			}

			if (!regions.TryGetValue(position, out List<OwnerBucket> list))
			{
				list = new List<OwnerBucket>();
				regions[position] = list;
			}
			list.Add(bucket);
		}

		if (regions.Count > 0)
		{
			List<KeyValuePair<HintPosition, List<OwnerBucket>>> ordered =
				new List<KeyValuePair<HintPosition, List<OwnerBucket>>>(regions);
			ordered.Sort(static (KeyValuePair<HintPosition, List<OwnerBucket>> x, KeyValuePair<HintPosition, List<OwnerBucket>> y) =>
			{
				int compare = x.Key.Tier.CompareTo(y.Key.Tier);
				if (compare != 0)
				{
					return compare;
				}
				compare = x.Key.Anchor.CompareTo(y.Key.Anchor);
				return (compare != 0) ? compare : x.Key.OffsetUnits.CompareTo(y.Key.OffsetUnits);
			});

			foreach (KeyValuePair<HintPosition, List<OwnerBucket>> pair in ordered)
			{
				AppendGroupRows(rows, pair.Value, pair.Key, padRows, null, null, ref anyContent);
			}
		}

		if (bottomOwners.Count > 0 || nativeLines.Count > 0 || transientLines.Count > 0)
		{
			// 不自动避让: 常驻归属按锁定行号从上到下排列(行号大的在上),
			// 这样输出顺序与"行号 = 绝对行位"一致, voffset 不必交换行序。
			if (LockSlotPositions && bottomOwners.Count > 1)
			{
				bottomOwners.Sort(static (OwnerBucket a, OwnerBucket b) => b.FixedRow.CompareTo(a.FixedRow));
			}
			AppendGroupRows(rows, bottomOwners, HintPosition.Default, padRows, nativeLines, transientLines, ref anyContent);
		}

		return rows;
	}

	/// <summary>把一个"区"编译成若干 <see cref="LayoutRow"/>(复用既有行装配, 保证不变量不变)。</summary>
	private void AppendGroupRows(
		List<LayoutRow> rows, List<OwnerBucket> group, HintPosition position, bool padRows,
		List<string>? nativeLines, List<string>? transientLines, ref bool anyContent)
	{
		List<int> units = new List<int>(group.Count);
		List<List<string>> lines = new List<List<string>>(group.Count);
		foreach (OwnerBucket bucket in group)
		{
			units.Add(bucket.Units);
			lines.Add(bucket.Lines);
		}

		List<LayoutRow> part = BuildRows(
			padRows,
			(nativeLines is null) ? 0 : VolatileRows,
			RowsPerPlugin,
			PersistentRowsMax,
			nativeLines ?? EmptyLines,
			units,
			lines,
			transientLines ?? EmptyLines,
			out bool partAny);

		anyContent |= partAny;

		// 逐行标注"锁定行号": 常驻归属从底部第 0 行开始, 易变区单独标记。
		// 行号一旦分配就不再变动 —— 这正是"位置固定后不允许挪动"的落点。
		int perOwner = ((RowsPerPlugin <= 0) ? int.MaxValue : RowsPerPlugin);
		int spacing = (perOwner == int.MaxValue) ? 1 : Math.Max(1, perOwner);
		int index = 0;

		int volatileCount = padRows
			? ((nativeLines is null) ? 0 : Math.Max(0, VolatileRows))
			: (((nativeLines?.Count) ?? 0) + ((transientLines?.Count) ?? 0));

		while (index < volatileCount && index < part.Count)
		{
			part[index].FixedRow = index;
			part[index].IsVolatile = true;
			index++;
		}

		foreach (OwnerBucket bucket in group)
		{
			int take = Math.Min(bucket.Lines.Count, perOwner);
			int reserve = padRows ? Math.Min(bucket.Units, perOwner) : take;
			int ownerRowBase = bucket.FixedRow * spacing;

			for (int k = 0; k < take && index < part.Count; k++, index++)
			{
				part[index].FixedRow = ownerRowBase + k;
			}

			if (padRows)
			{
				for (int k = take; k < reserve && index < part.Count; k++, index++)
				{
					part[index].FixedRow = ownerRowBase + k;
				}
			}
		}

		// 兜底: 任何没被标注到的行(理论上不会)按出现顺序给号
		while (index < part.Count)
		{
			part[index].FixedRow = index;
			index++;
		}

		foreach (LayoutRow row in part)
		{
			row.Position = position;
			rows.Add(row);
		}
	}

	/// <summary>是否存在"非默认位置"的行 —— 决定走分区定位合成还是沿用旧合成路径。</summary>
	internal static bool HasPositionedRows(List<LayoutRow> rows)
	{
		for (int i = 0; i < rows.Count; i++)
		{
			if (!rows[i].Position.IsDefault)
			{
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// <b>分配 / 取回一个归属的锁定行号</b> —— 「位置一旦固定即锁定」的落点。
	///
	/// <para>首次见到该归属时, 把它追加到对应位置区的末尾并记下行号; 之后一律返回<b>同一行号</b>。
	/// 由于摆放只按行号计算(与区里有多少行无关), 别的插件出现/消失/内容增减都<b>不会推动它</b>。</para>
	///
	/// <para>归属若显式改了位置(API / 配置), 会在新区重新取号; 旧区保留一个空位,
	/// 以保证其它插件的行号不受牵连。</para>
	/// </summary>
	private int EnsureLockedRow(string owner, HintPosition position)
	{
		lock (_sync)
		{
			if (_lockedRows.TryGetValue(owner, out (HintPosition Position, int Row) locked)
				&& locked.Position.Equals(position))
			{
				return locked.Row;
			}

			if (!_regionOrder.TryGetValue(position, out List<string> list))
			{
				list = new List<string>();
				_regionOrder[position] = list;
			}

			int row = list.Count;
			list.Add(owner);
			_lockedRows[owner] = (position, row);
			return row;
		}
	}

	/// <summary>
	/// <b>分区定位合成</b> —— 每个位置区各自摆到绝对位置, 逐行给 <c>&lt;voffset&gt;</c> 修正。
	///
	/// <para>目标位置(距屏幕底): 底档 = 0(自然堆叠); 中档 = 区垂直居中于 屏高/2;
	/// 顶档 = 区顶贴屏高。再叠加该区的 <c>OffsetUnits</c>(正 = 上移)。</para>
	///
	/// <para>最后减去该行的"自然距底"(它下面所有行的高度和)即为所需 voffset ——
	/// 因为提示块是底部锚定的, 自然堆叠下每行都有确定的初始位置。</para>
	/// </summary>
	internal static string ComposePositionedBlock(
		List<LayoutRow> rows, float screenHeight, float rowHeight, float sign, Func<string, int> measureRows,
		bool lockDefaultRows = false)
	{
		if (rows == null || rows.Count == 0)
		{
			return string.Empty;
		}

		int count = rows.Count;
		float unit = ((rowHeight > 0f) ? rowHeight : 30f);
		float screen = ((screenHeight > 0f) ? screenHeight : 2140f);

		float[] natural = new float[count];
		float[] heights = new float[count];
		float accumulated = 0f;
		for (int i = count - 1; i >= 0; i--)
		{
			int visual = 0;
			if (rows[i].Text.Length > 0)
			{
				visual = ((measureRows == null) ? 1 : Math.Max(1, measureRows(rows[i].Text)));
			}
			heights[i] = visual * unit;
			natural[i] = accumulated;
			accumulated += heights[i];
		}

		// 逐行按【锁定行号】摆放 —— 不再按"区内累计高度"堆叠。
		//
		// 关键: 每行的目标高度只由它自己的锁定行号决定, 基准只锚定"第 0 行",
		// 与这个位置区里当前有多少行【完全无关】。因此:
		//   · 别的插件出现/消失/内容变化, 都不会推动已经锁定的行;
		//   · 这就是"位置一旦固定即锁定, 不允许挪动"。
		// 不自动避让: 常驻区从底部第 0 行向上排; 易变区固定在常驻区之上。
		// persistentSlots 只统计常驻行, 与当前有没有一次性提示无关。
		int persistentSlots = 0;
		int volatileTotal = 0;
		if (lockDefaultRows)
		{
			for (int i = 0; i < count; i++)
			{
				if (rows[i].IsVolatile)
				{
					volatileTotal++;
				}
				else if (rows[i].Position.IsDefault)
				{
					persistentSlots = Math.Max(persistentSlots, rows[i].FixedRow + 1);
				}
			}
		}

		List<string> outLines = new List<string>(count);
		int volatileSeen = 0;
		for (int i = 0; i < count; i++)
		{
			int volatileIndex = rows[i].IsVolatile ? volatileSeen++ : -1;
			if (rows[i].Text.Length == 0)
			{
				continue;
			}

			// 易变区里自带绝对位置标签的文本(例如聊天 HUD 的 <voffset=1900><align=left>)：
			// 原样放行, 不再叠加合并器的 voffset, 否则两个偏移会相加把整块顶出屏幕。
			if (volatileIndex >= 0 && LooksSelfPositioned(rows[i].Text))
			{
				outLines.Add(rows[i].Text);
				continue;
			}

			HintPosition position = rows[i].Position;
			int row = Math.Max(0, rows[i].FixedRow);

			// 自定位(插件自带位置标签)的行: 原样放行, 绝不叠加 voffset ——
			// 从 RueI / HintServiceMeow / 原生 TMP 过来的 UI, 位置一动不动。
			if (position.IsSelfPositioned)
			{
				outLines.Add(rows[i].Text);
				continue;
			}

			// 默认位置(未声明任何位置)的行:
			//   · 不自动避让(默认) → 按锁定行号固定摆放, 新 UI 出现不会推动旧 UI;
			//   · 关闭时 → 沿用原有"底部自然堆叠"。
			if (position.IsDefault)
			{
				if (!lockDefaultRows)
				{
					outLines.Add(rows[i].Text);
					continue;
				}

				// 易变区在上, 输出顺序本身是从上到下; 行号按相反方向分配,
				// 让第 0 条临时提示落在最上面, 最后一条贴着常驻区。
				int defaultRow = volatileIndex >= 0
					? persistentSlots + (volatileTotal - 1 - volatileIndex)
					: Math.Max(0, rows[i].FixedRow);
				float defaultDesired = defaultRow * unit;
				float defaultDelta = defaultDesired - natural[i];
				if (Math.Abs(defaultDelta) < 0.5f)
				{
					outLines.Add(rows[i].Text);
				}
				else
				{
					float defaultVOffset = defaultDelta * ((sign < 0f) ? -1f : 1f);
					outLines.Add("<voffset=" + defaultVOffset.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + ">" + rows[i].Text);
				}
				continue;
			}

			float basePosition;
			float stepSign;   // +1 = 行号越大越靠上; -1 = 行号越大越靠下
			if (position.HasScale)
			{
				// 0–1000 纵向标尺(生态通用): 0 = 屏幕底, 500 = 屏幕中, 1000 = 屏幕顶。
				// 第 0 行落在标尺所示高度, 后续行往下排。
				basePosition = position.Scale / 1000f * screen;
				stepSign = -1f;
			}
			else if (position.Tier == 2)
			{
				basePosition = screen - unit;   // 顶档: 第 0 行贴顶, 后续行往下
				stepSign = -1f;
			}
			else if (position.Tier == 1)
			{
				basePosition = screen * 0.5f;   // 中档: 第 0 行落在中线, 后续行往下(与"中部再往下 N"一致)
				stepSign = -1f;
			}
			else
			{
				basePosition = 0f;              // 底档: 第 0 行贴底, 后续行往上
				stepSign = 1f;
			}

			float desired = basePosition + (stepSign * row * unit) + position.OffsetUnits;
			float delta = desired - natural[i];
			if (Math.Abs(delta) < 0.5f)
			{
				outLines.Add(rows[i].Text);
			}
			else
			{
				float voffset = delta * ((sign < 0f) ? -1f : 1f);
				outLines.Add("<voffset=" + voffset.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + ">" + rows[i].Text);
			}
		}

		return HintFormat.JoinLines(outLines);
	}

	/// <summary>提示区可用宽度(与 RueI 用的显示区同一量级: 参考屏 1200 × 1080)。</summary>
	private const float HintAreaWidth = 1200f;

	private static readonly System.Text.RegularExpressions.Regex RichTagRegex =
		new System.Text.RegularExpressions.Regex("<[^>]*>", System.Text.RegularExpressions.RegexOptions.Compiled);

	/// <summary>
	/// 用内嵌度量表估一段提示文本会占几个视觉行(去掉富文本标签再量宽度, 再按提示区宽度折算)。
	/// <para>算偏移必须知道每行实际占几行 —— 否则长文本换行后会盖住下一行。</para>
	/// </summary>
	private int MeasureVisualRows(string? text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return 1;
		}
		try
		{
			if (!TextMetrics.IsLoaded)
			{
				TextMetrics.Load();
			}
			string plain = RichTagRegex.Replace(text, string.Empty);
			float width = TextMetrics.MeasureAtSize(plain, OffsetFontSize);
			if (width <= 0f)
			{
				return 1;
			}
			return Math.Max(1, (int)Math.Ceiling(width / HintAreaWidth));
		}
		catch (Exception)
		{
			return 1;
		}
	}

	/// <summary>一行在布局里的位置(槽位)与内容。<c>Text</c> 为空 = 占位空行。</summary>
	internal sealed class LayoutRow
	{
		public int Slot;
		public string Text = string.Empty;

		/// <summary>该行的屏幕位置(默认 = 底部中央自然堆叠)。</summary>
		public HintPosition Position = HintPosition.Default;

		/// <summary>
		/// <b>锁定行号</b>(位置固定后不再变动)。
		/// <para>归属首次出现时分配, 之后<b>永不重排</b> —— 别的插件来去、内容多少, 都不会推动这一行。
		/// 这是"位置一旦固定即锁定"的实现基础。</para>
		/// </summary>
		public int FixedRow;

		/// <summary>易变区行(一次性提示 / 吸收的原生提示): 固定在常驻区之上, 不参与常驻行号。</summary>
		public bool IsVolatile;
	}

	/// <summary>
	/// 行装配(纯函数, 不碰游戏对象): 决定这一帧每个槽位放什么。
	/// <para>layout = [易变区(固定 volatileRows 行: 原生 → 一次性 → 空行)] + [常驻区(每个归属按"单元数"预留行, 空则空行)]。</para>
	/// <para>关键不变量: <b>槽位总数只跟"归属数 × 每归属单元数上限"有关, 与这一帧有没有内容无关</b>。</para>
	/// </summary>
	internal static List<LayoutRow> BuildRows(
		bool padRows, int volatileRows, int rowsPerPlugin, int persistentRowsMax,
		List<string> nativeLines, List<int> ownerUnits, List<List<string>> ownerLines, List<string> transientLines,
		out bool anyContent)
	{
		anyContent = nativeLines.Count > 0 || transientLines.Count > 0;
		for (int i = 0; i < ownerLines.Count && !anyContent; i++)
		{
			if (ownerLines[i].Count > 0)
			{
				anyContent = true;
			}
		}

		int perOwner = ((rowsPerPlugin <= 0) ? int.MaxValue : rowsPerPlugin);
		int paddingCap = ((persistentRowsMax <= 0) ? int.MaxValue : persistentRowsMax);

		List<LayoutRow> result = new List<LayoutRow>(volatileRows + ownerLines.Count + 4);
		if (padRows)
		{
			// 固定行位: 易变区高度写死, 不足补空行、超了丢最老的
			int rows2 = Math.Max(0, volatileRows);
			int natives = Math.Min(nativeLines.Count, rows2);
			for (int i = 0; i < natives; i++)
			{
				result.Add(new LayoutRow { Slot = result.Count, Text = nativeLines[i] });
			}
			int room = rows2 - natives;
			if (room > 0 && transientLines.Count > 0)
			{
				int start = Math.Max(0, transientLines.Count - room);
				for (int i = start; i < transientLines.Count && result.Count < rows2; i++)
				{
					result.Add(new LayoutRow { Slot = result.Count, Text = transientLines[i] });
				}
			}
			while (result.Count < rows2)
			{
				result.Add(new LayoutRow { Slot = result.Count, Text = string.Empty });
			}
		}
		else
		{
			// 省屏模式: 一条空行都不补(紧凑与偏移模式都靠这个)
			foreach (string line in nativeLines)
			{
				result.Add(new LayoutRow { Slot = result.Count, Text = line });
			}
			foreach (string line in transientLines)
			{
				result.Add(new LayoutRow { Slot = result.Count, Text = line });
			}
		}

		for (int i = 0; i < ownerLines.Count; i++)
		{
			List<string> lines = ownerLines[i];
			int reserve = Math.Min(ownerUnits[i], perOwner);
			int take = Math.Min(lines.Count, perOwner);
			for (int k = 0; k < take; k++)
			{
				result.Add(new LayoutRow { Slot = result.Count, Text = lines[k] });
			}
			// 只有"补空行"模式才补空格位(补空行总量受 paddingCap 限制; 有内容的行永远不会被丢)。
			// offsets 模式不补 —— 它靠给每行算绝对偏移来稳住位置, 不需要空行占屏。
			if (padRows)
			{
				for (int k = take; k < reserve && result.Count < paddingCap; k++)
				{
					result.Add(new LayoutRow { Slot = result.Count, Text = string.Empty });
				}
			}
		}
		return result;
	}

	/// <summary>安静模式/补空行模式的投影: 直接把每个槽位的文本拼起来(与旧行为逐字一致)。</summary>
	internal static List<string> AssembleLayout(
		bool fixedLayout, int volatileRows, int rowsPerPlugin, int persistentRowsMax,
		List<string> nativeLines, List<int> ownerUnits, List<List<string>> ownerLines, List<string> transientLines,
		out bool anyContent)
	{
		List<LayoutRow> rows = BuildRows(fixedLayout, volatileRows, rowsPerPlugin, persistentRowsMax,
			nativeLines, ownerUnits, ownerLines, transientLines, out anyContent);
		List<string> lines = new List<string>(rows.Count);
		foreach (LayoutRow row in rows)
		{
			lines.Add(row.Text);
		}
		return lines;
	}

	/// <summary>
	/// 偏移模式的投影(思路取自 CC0 的 RueI: "不是网格/行基, 而是算偏移"):
	/// <para>每个槽位的目标位置是固定的 —— 距块底 <c>(槽位总数-1-槽位) × 行高</c>;</para>
	/// <para>实际下发时 <b>只输出有内容的行</b>, 每行加一个 <c>&lt;voffset&gt;</c> 修正量,
	/// 把它从"自然堆叠位置"拉到"目标位置"。因为每一行都被独立定位,
	/// 缺席的槽位既不占屏、也推不动别人 —— 这就是它比补空行更好的地方。</para>
	/// <para><paramref name="measureRows"/>: 给一段文本, 返回它会占几个视觉行(用 TextMetrics 量宽度再折算);
	/// 传成注入式是为了能离线断言。</para>
	/// </summary>
	internal static string ComposeOffsetBlock(List<LayoutRow> rows, float rowHeight, float sign, Func<string, int> measureRows)
	{
		if (rows == null || rows.Count == 0)
		{
			return string.Empty;
		}
		int totalSlots = rows.Count;
		float h = ((rowHeight > 0f) ? rowHeight : 30f);

		// 先算每行的"自然距底"(自然堆叠下, 它下面那些行的高度和)
		float[] natural = new float[rows.Count];
		float acc = 0f;
		for (int i = rows.Count - 1; i >= 0; i--)
		{
			natural[i] = acc;
			if (rows[i].Text.Length > 0)
			{
				int visual = ((measureRows == null) ? 1 : measureRows(rows[i].Text));
				acc += Math.Max(1, visual) * h;
			}
		}

		List<string> outLines = new List<string>(rows.Count);
		for (int i = 0; i < rows.Count; i++)
		{
			if (rows[i].Text.Length == 0)
			{
				continue;
			}
			float desired = (totalSlots - 1 - rows[i].Slot) * h;
			float delta = desired - natural[i];
			if (Math.Abs(delta) < 0.5f)
			{
				outLines.Add(rows[i].Text);
			}
			else
			{
				float v = delta * ((sign < 0f) ? -1f : 1f);
				outLines.Add("<voffset=" + v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + ">" + rows[i].Text);
			}
		}
		return HintFormat.JoinLines(outLines);
	}

	private void ShowMerged(ReferenceHub hub, string text, float duration)
	{
		//IL_000e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0014: Expected Obj, but got Unknown
		//IL_001b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0021: Expected Obj, but got Unknown
		TextHint val = new TextHint(text, new HintParameter[1] { (HintParameter)new StringHintParameter(string.Empty) }, (HintEffect[]?)null, duration);
		lock (_sync)
		{
			_ownHints.Add((Hint)(object)val);
			HintsSent++;
		}
		try
		{
			if (!TrySendDirect(hub, (Hint)(object)val))
			{
				hub.hints.Show((Hint)(object)val);
			}
		}
		finally
		{
			lock (_sync)
			{
				_ownHints.Remove((Hint)(object)val);
			}
		}
	}

	private static bool TrySendDirect(ReferenceHub hub, Hint hint)
	{
		return EngineDirect.SendHint(hub, hint);
	}

	private void EnsureRenderUnitsLocked()
	{
		long currentVersion = UiSlotRegistry.CurrentVersion;
		if (_renderUnits != null && _unitsRevision == _channelRevision && _slotRevision == currentVersion)
		{
			return;
		}
		List<RenderUnit> list = new List<RenderUnit>(_channels.Count + _sources.Count + 4);
		foreach (HintChannel value in _channels.Values)
		{
			list.Add(new RenderUnit(value.Priority, value.ModuleId, UnitKind.Channel, value, null, null));
		}
		foreach (IHintTextSource value2 in _sources.Values)
		{
			list.Add(new RenderUnit(value2.Priority, value2.ModuleId, UnitKind.Source, null, value2, null));
		}
		foreach (UiSlot item in UiSlotRegistry.SortedSlots(UiSurface.Hint))
		{
			list.Add(new RenderUnit(item.Priority, item.SlotId, UnitKind.Slot, null, null, item));
		}
		list.Sort((RenderUnit a, RenderUnit b) =>
		{
			int num = a.Priority.CompareTo(b.Priority);
			return (num == 0) ? string.CompareOrdinal(a.ModuleId, b.ModuleId) : num;
		});
		_renderUnits = list;
		_unitsRevision = _channelRevision;
		_slotRevision = currentVersion;
	}

	private void PruneTransientsLocked()
	{
		// 必须整链扫描: 链表按插入顺序排列, 而每条的 Until 由各自的 duration 决定,
		// 所以"后插入的更短命"是完全可能的 —— 只看表头的话, 被长命提示压在后面的短命提示
		// 会一直留着(并且每轮仍被当成有效内容参与合成), 表现为 ShowTransient("B", 3s) 在
		// ShowTransient("A", 30s) 之后要等 30 秒才消失。
		float now = Time.time;
		LinkedListNode<TransientHint> node = _transients.First;
		while (node != null)
		{
			LinkedListNode<TransientHint> next = node.Next;
			if (node.Value.Hub == (ReferenceHub)null || now >= node.Value.Until)
			{
				_transients.Remove(node);
			}
			node = next;
		}
	}

	private void PruneStatesLocked()
	{
		ReferenceHub[] array = _states.Keys.Where((ReferenceHub h) => h == (ReferenceHub)null).ToArray();
		foreach (ReferenceHub key in array)
		{
			_states.Remove(key);
		}
	}

	private static bool SafeFilter(Func<ReferenceHub, bool> filter, string moduleId, ReferenceHub hub)
	{
		try
		{
			return filter(hub);
		}
		catch (Exception arg)
		{
			Logger.Error(Lang.Format("broker.filterError", moduleId, arg));
			return false;
		}
	}

	private IEnumerator<float> LoopRoutine()
	{
		float sinceFull = 0f;
		while (true)
		{
			yield return Timing.WaitForSeconds(0.04f);
			sinceFull += 0.04f;
			bool flag = sinceFull >= _refresh;
			if (flag)
			{
				sinceFull = 0f;
			}
			try
			{
				Tick(flag);
			}
			catch (Exception ex)
			{
				Logger.Error(Lang.Format("broker.refreshError", ex));
				UiLog.Report("BrokerLoop", ex);
			}
		}
	}

	/// <summary>文本是否自带绝对位置标签（聊天 HUD 等自定位文本）。</summary>
	private static bool LooksSelfPositioned(string text)
	{
		string trimmed = text.TrimStart();
		return trimmed.StartsWith("<voffset", StringComparison.OrdinalIgnoreCase)
			|| trimmed.StartsWith("<pos", StringComparison.OrdinalIgnoreCase);
	}
}
