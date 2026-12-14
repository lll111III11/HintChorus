namespace HintChorus.Core.Identity;

/// <summary>
/// <b>HC Virtual ID</b> —— 本项目 UiId 体系的正式名称。
///
/// <para>架构定位：HintChorus 是一层<b>虚拟 UI 层</b>。插件调用游戏真实 UI API 时，
/// 会认为自己调用到了一个真实的提示口 / 广播口 / 控制台；实际上调用被虚拟层接住，
/// 按「UI 表面 + 调用方 + 注册点」派生出 HC Virtual ID，写入该 ID 专属的信口，
/// 由异步同步队列统一合并渲染。</para>
///
/// <para>本类别名 <see cref="UiId"/> / <see cref="UiIdCatalog"/>，不改变既有 API；
/// 对外文档与命令统一使用 <see cref="Name"/>。</para>
/// </summary>
public static class HcVirtualId
{
    /// <summary>正式名称。</summary>
    public const string Name = "HC Virtual ID";

    /// <summary>缩写。</summary>
    public const string Abbreviation = "HCVID";

    /// <summary>完整名称（版本化命名空间，用于确定性 UUID）。</summary>
    public const string Namespace = "HintChorus.UiId/v1";

    /// <summary>HC Virtual ID 目录（与 <see cref="UiIdCatalog.Instance"/> 等价）。</summary>
    public static IUiIdCatalog Catalog => UiIdCatalog.Instance;

    /// <summary>当前已知的 HC Virtual ID 数量。</summary>
    public static int Count => UiIdCatalog.Instance.Count;

    /// <summary>异步同步队列的待处理数量。</summary>
    public static int PendingSyncCount => Virtualization.VirtualUiQueue.PendingCount;
}
