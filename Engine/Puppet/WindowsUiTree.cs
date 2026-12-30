using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// Windows UI Automation reader for the window in front: one cached FindAll over the control view (on-screen elements
/// only), projected to interactable roles. Read-only (never invokes, focuses or types). Bounded by
/// <see cref="Budget"/>: a window that takes longer, or has no accessible elements (canvas apps), yields an empty list
/// and Puppet works from the screenshot alone. COM objects are created and used on the calling thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsUiTree
{
    /// <summary>Longest a snapshot may take before it is dropped for this call.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1500);

    private const int UIA_NamePropertyId = 30005, UIA_ControlTypePropertyId = 30003, UIA_BoundingRectanglePropertyId = 30001,
        UIA_IsEnabledPropertyId = 30010, UIA_IsOffscreenPropertyId = 30022, UIA_ValueValuePropertyId = 30045;

    private static readonly Dictionary<int, string> Roles = new()
    {
        [50000] = "button", [50002] = "checkbox", [50003] = "combobox", [50004] = "edit", [50005] = "link",
        [50007] = "listitem", [50008] = "list", [50009] = "menu", [50011] = "menuitem", [50013] = "radio",
        [50015] = "slider", [50016] = "spinner", [50018] = "tab", [50019] = "tabitem", [50024] = "treeitem",
        [50023] = "tree", [50030] = "document", [50031] = "splitbutton", [50028] = "dataitem", [50029] = "cell",
    };

    private IUIAutomation? _uia;
    private IUIAutomationCacheRequest? _cache;
    private object? _onScreen;

    /// <summary>Elements of <paramref name="hwnd"/> (a top-level window), or empty.</summary>
    public IReadOnlyList<PuppetElement> Read(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return [];
        try
        {
            Init();
            var sw = Stopwatch.StartNew();
            var root = _uia!.ElementFromHandle(hwnd);
            var all = root.FindAllBuildCache(4 /* Descendants */, _onScreen!, _cache!);
            var list = new List<PuppetElement>();
            int n = all.Length;
            for (int i = 0; i < n && sw.Elapsed < Budget; i++)
            {
                var e = all.GetElement(i);
                if (!Roles.TryGetValue(e.CachedControlType, out var role)) continue;
                var r = e.CachedBoundingRectangle;
                if (r.Right <= r.Left || r.Bottom <= r.Top) continue;
                string? value = null;
                try { value = e.GetCachedPropertyValue(UIA_ValueValuePropertyId) as string; } catch { }
                list.Add(new PuppetElement("", role, e.CachedName ?? "", string.IsNullOrEmpty(value) ? null : value,
                    new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top), e.CachedIsEnabled != 0));
            }
            return list;
        }
        catch (COMException) { return []; }
        catch (InvalidCastException) { return []; }
    }

    private void Init()
    {
        if (_uia != null) return;
        _uia = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"))!)!;
        _cache = _uia.CreateCacheRequest();
        foreach (int p in new[] { UIA_NamePropertyId, UIA_ControlTypePropertyId, UIA_BoundingRectanglePropertyId, UIA_IsEnabledPropertyId, UIA_ValueValuePropertyId })
            _cache.AddProperty(p);
        _cache.TreeScope = 7;   // element | children | descendants
        _cache.TreeFilter = _uia.ControlViewCondition;
        _onScreen = _uia.CreatePropertyCondition(UIA_IsOffscreenPropertyId, false);
    }

    // ---- minimal COM declarations (vtable order matters; only the members used are called) ----

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        int CompareElements(IUIAutomationElement a, IUIAutomationElement b);
        int CompareRuntimeIds(IntPtr a, IntPtr b);
        IUIAutomationElement GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr hwnd);
        IUIAutomationElement ElementFromPoint(Win32.POINT pt);
        IUIAutomationElement GetFocusedElement();
        IUIAutomationElement GetRootElementBuildCache(IUIAutomationCacheRequest c);
        IUIAutomationElement ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest c);
        IUIAutomationElement ElementFromPointBuildCache(Win32.POINT pt, IUIAutomationCacheRequest c);
        IUIAutomationElement GetFocusedElementBuildCache(IUIAutomationCacheRequest c);
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreateTreeWalker([MarshalAs(UnmanagedType.IUnknown)] object cond);
        object ControlViewWalker { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        object ContentViewWalker { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        object RawViewWalker { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        object RawViewCondition { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        object ControlViewCondition { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        object ContentViewCondition { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
        IUIAutomationCacheRequest CreateCacheRequest();
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreateTrueCondition();
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreateFalseCondition();
        [return: MarshalAs(UnmanagedType.IUnknown)] object CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
    }

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        void AddProperty(int propertyId);
        void AddPattern(int patternId);
        IUIAutomationCacheRequest Clone();
        int TreeScope { get; set; }
        object TreeFilter { [return: MarshalAs(UnmanagedType.IUnknown)] get; [param: MarshalAs(UnmanagedType.IUnknown)] set; }
        int AutomationElementMode { get; set; }
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        int Length { get; }
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        IntPtr GetRuntimeId();
        IUIAutomationElement FindFirst(int scope, [MarshalAs(UnmanagedType.IUnknown)] object cond);
        IUIAutomationElementArray FindAll(int scope, [MarshalAs(UnmanagedType.IUnknown)] object cond);
        IUIAutomationElement FindFirstBuildCache(int scope, [MarshalAs(UnmanagedType.IUnknown)] object cond, IUIAutomationCacheRequest c);
        IUIAutomationElementArray FindAllBuildCache(int scope, [MarshalAs(UnmanagedType.IUnknown)] object cond, IUIAutomationCacheRequest c);
        IUIAutomationElement BuildUpdatedCache(IUIAutomationCacheRequest c);
        object GetCurrentPropertyValue(int id);
        object GetCurrentPropertyValueEx(int id, int ignoreDefault);
        object GetCachedPropertyValue(int id);
        object GetCachedPropertyValueEx(int id, int ignoreDefault);
        IntPtr GetCurrentPatternAs(int id, ref Guid riid);
        IntPtr GetCachedPatternAs(int id, ref Guid riid);
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int id);
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCachedPattern(int id);
        IUIAutomationElement GetCachedParent();
        IUIAutomationElementArray GetCachedChildren();
        // Current* properties (unused, kept for vtable order).
        int CurrentProcessId { get; }
        int CurrentControlType { get; }
        string CurrentLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentName { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentAcceleratorKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentAccessKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentHasKeyboardFocus { get; }
        int CurrentIsKeyboardFocusable { get; }
        int CurrentIsEnabled { get; }
        string CurrentAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentClassName { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentHelpText { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentCulture { get; }
        int CurrentIsControlElement { get; }
        int CurrentIsContentElement { get; }
        int CurrentIsPassword { get; }
        IntPtr CurrentNativeWindowHandle { get; }
        string CurrentItemType { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsOffscreen { get; }
        int CurrentOrientation { get; }
        string CurrentFrameworkId { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsRequiredForForm { get; }
        string CurrentItemStatus { [return: MarshalAs(UnmanagedType.BStr)] get; }
        Win32.RECT CurrentBoundingRectangle { get; }
        IUIAutomationElement CurrentLabeledBy { get; }
        string CurrentAriaRole { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CurrentAriaProperties { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CurrentIsDataValidForForm { get; }
        IUIAutomationElementArray CurrentControllerFor { get; }
        IUIAutomationElementArray CurrentDescribedBy { get; }
        IUIAutomationElementArray CurrentFlowsTo { get; }
        string CurrentProviderDescription { [return: MarshalAs(UnmanagedType.BStr)] get; }
        // Cached* properties.
        int CachedProcessId { get; }
        int CachedControlType { get; }
        string CachedLocalizedControlType { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CachedName { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CachedAcceleratorKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CachedAccessKey { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CachedHasKeyboardFocus { get; }
        int CachedIsKeyboardFocusable { get; }
        int CachedIsEnabled { get; }
        string CachedAutomationId { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CachedClassName { [return: MarshalAs(UnmanagedType.BStr)] get; }
        string CachedHelpText { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CachedCulture { get; }
        int CachedIsControlElement { get; }
        int CachedIsContentElement { get; }
        int CachedIsPassword { get; }
        IntPtr CachedNativeWindowHandle { get; }
        string CachedItemType { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CachedIsOffscreen { get; }
        int CachedOrientation { get; }
        string CachedFrameworkId { [return: MarshalAs(UnmanagedType.BStr)] get; }
        int CachedIsRequiredForForm { get; }
        string CachedItemStatus { [return: MarshalAs(UnmanagedType.BStr)] get; }
        Win32.RECT CachedBoundingRectangle { get; }
    }
}
