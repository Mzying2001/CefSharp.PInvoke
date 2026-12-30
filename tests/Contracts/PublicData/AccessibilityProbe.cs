#if LIVE_PROTOCOL
using CefSharp;
using System.Collections;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;

public class AccessibilityProbe : DispatchProxy
{
    private object? value;

    private static IValue Value(object? item)
    {
        var proxy = (AccessibilityProbe)Create(typeof(IValue), typeof(AccessibilityProbe));
        proxy.value = item;
        return (IValue)proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
    {
        "GetString" or "GetInt" or "GetDouble" or "GetList" or "GetDictionary" => value,
        "get_Type" => value is IDictionary<string, IValue> ? CefSharp.Enums.ValueType.Dictionary : CefSharp.Enums.ValueType.Invalid,
        "Dispose" => null,
        _ => throw new InvalidOperationException(method.Name)
    };

    public static void Verify(List<object> records)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Wpf.dll"));
        var owner = (FrameworkElement)Activator.CreateInstance(assembly.GetType("CefSharp.Wpf.ChromiumWebBrowser", true)!)!;
        using var lifetime = (IDisposable)owner;
        var window = new Window { Content = owner, Left = -5000, Top = -5000, Width = 320, Height = 240,
            ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            VerifyTree(assembly, owner, records);
            VerifyTabPeers(assembly, window, records);
        }
        finally { window.Close(); }
    }

    private static void VerifyTabPeers(Assembly assembly, Window window, List<object> records)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var first = new System.Windows.Controls.Button { Content = "first content" };
        var second = new System.Windows.Controls.Button { Content = "second content" };
        var tabs = new System.Windows.Controls.TabControl();
        tabs.Items.Add(new System.Windows.Controls.TabItem { Header = "First", Content = first });
        tabs.Items.Add(new System.Windows.Controls.TabItem { Header = "Second", Content = second });
        window.Content = tabs;
        var type = assembly.GetType("CefSharp.Wpf.Experimental.Accessibility.TabControlAutomationPeer", true)!;
        var constructor = type.GetConstructor([typeof(UIElement)])!;
        var peer = (UIElementAutomationPeer)constructor.Invoke([tabs]);
        var children = type.GetMethod("GetChildrenCore", flags)!;
        if (!ReferenceEquals(peer.Owner, tabs)) throw new InvalidDataException("Tab peer owner");
        for (int i = 0; i < tabs.Items.Count; i++)
        {
            tabs.SelectedIndex = i;
            window.UpdateLayout();
            var expected = i == 0 ? first : second;
            var inactive = i == 0 ? second : first;
            var visible = ((IList)children.Invoke(peer, null)!).OfType<UIElementAutomationPeer>();
            if (!visible.Any(item => item.Owner == expected) || visible.Any(item => item.Owner == inactive))
                throw new InvalidDataException("Selected tab accessibility children");
        }
        foreach (var method in new MethodBase[] { constructor, children })
            records.Add(new { type = type.FullName, method.Name, id = $"CefSharp.Wpf/0x{method.MetadataToken:x8}" });
    }

    private static void VerifyTree(Assembly assembly, FrameworkElement owner, List<object> records)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        void Record(MemberInfo member) => records.Add(new
        {
            type = member.DeclaringType!.FullName, member.Name, id = $"CefSharp.Wpf/0x{member.MetadataToken:x8}"
        });
        object? Call(object instance, string name, params object?[] args)
        {
            var type = instance as Type ?? instance.GetType();
            MethodBase method = name == ".ctor" ? type.GetConstructors(flags).Single() : type.GetMethod(name, flags)!;
            var value = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(instance, args);
            Record(method);
            return value;
        }
        void Check(object instance, string name, object? expected, params object?[] args)
        {
            var result = Call(instance, name, args);
            if (!Equals(result, expected)) throw new InvalidDataException($"{name}: {result} vs {expected}");
        }
        Type Resolve(string name) => assembly.GetType("CefSharp.Wpf.Experimental.Accessibility." + name, true)!;
        Dictionary<string, IValue> Data(params (string Key, object? Value)[] fields) =>
            fields.ToDictionary(f => f.Key, f => Value(f.Value), StringComparer.Ordinal);
        List<IValue> Items(params object[] items) => items.Select(Value).ToList();

        var handler = Call(Resolve("AccessibilityHandler"), ".ctor", owner)!;
        var peer = Call(handler, "get_AutomationPeer")!;
        Check(peer, "GetNameCore", "Web Browser");
        Check(peer, "GetAutomationControlTypeCore", AutomationControlType.Group);
        Call(handler, "OnAccessibilityLocationChange", Value(null));
        Call(handler, "OnAccessibilityTreeChange", Value(4));
        if (((IList)Call(peer, "GetChildrenCore")!).Count != 0) throw new InvalidDataException("Read empty tree");
        var layout = Data(("event_type", "layoutComplete"));
        var focus = Data(("event_type", "focus"), ("id", 2));
        var root = Data(("id", 1), ("role", "rootWebArea"), ("child_ids", Items(2)),
            ("location", Data(("x", 10d), ("y", 20d), ("width", 100d), ("height", 80d))),
            ("attributes", Data(("scrollX", 2), ("scrollY", 3))));
        var child = Data(("id", 2), ("role", "button"), ("offset_container_id", 1),
            ("location", Data(("x", 5d), ("y", 7d), ("width", 40d), ("height", 24d))),
            ("attributes", Data(("name", "Button"), ("value", "fixture"), ("description", "Help"))));
        var update = Data(("root_id", 1), ("nodes", Items(root, child)));
        var change = Data(("ax_tree_id", "fixture"), ("events", Items(layout, focus)), ("updates", Items(update)));
        Call(handler, "OnAccessibilityTreeChange", Value(change));
        var tree = ((IList)Call(peer, "GetChildrenCore")!)[0]!;
        Check(tree, "get_Id", "fixture");
        Check(tree, "get_RootNodeId", 1);
        Check(tree, "get_FocusedNodeId", 2);
        var rootPeer = Call(tree, "GetRootNode")!;
        var node = ((IList)Call(rootPeer, "GetChildAccessibilityNodes")!).Cast<object>().Single();
        Check(tree, "GetFocusedNode", node);
        if (((IList)Call(tree, "GetChildrenCore")!).Cast<object>().Single() != rootPeer ||
            ((IList)Call(rootPeer, "GetChildrenCore")!).Cast<object>().Single() != node)
            throw new InvalidDataException("Children");
        var direct = Call(Resolve("AccessibilityNode"), ".ctor", owner, child, tree)!;
        Check(direct, "get_Id", 2);
        foreach (var (name, value) in new (string, object?)[]
        {
            ("get_Id", 2), ("get_Name", "Button"), ("get_Role", "button"), ("get_Value", "fixture"), ("get_Description", "Help"),
            ("IsOffscreenCore", false), ("GetOrientationCore", AutomationOrientation.None), ("GetItemTypeCore", "button"),
            ("GetClassNameCore", "CefSharpAccessibilityNode:button"), ("GetItemStatusCore", ""), ("IsRequiredForFormCore", false),
            ("IsKeyboardFocusableCore", true), ("HasKeyboardFocusCore", true), ("IsEnabledCore", true), ("IsPasswordCore", false),
            ("GetAutomationIdCore", "2"), ("GetNameCore", "Button"), ("GetAutomationControlTypeCore", AutomationControlType.Button),
            ("IsContentElementCore", true), ("IsControlElementCore", true), ("GetLabeledByCore", null), ("GetHelpTextCore", "Help"),
            ("GetAcceleratorKeyCore", ""), ("GetAccessKeyCore", ""), ("HasFocus", true)
        })
            Check(node, name, value);
        Check(node, "GetPattern", null, PatternInterface.Invoke);
        var location = Call(node, "GetLocation")!;
        foreach (var (property, value) in new[] { ("X", 13), ("Y", 24), ("Width", 40), ("Height", 24) })
            if (!Equals(location.GetType().GetProperty(property)!.GetValue(location), value)) throw new InvalidDataException(property);
        var point = (System.Windows.Point)Call(node, "CefPointToScreen", 13, 24)!;
        Check(node, "GetBoundingRectangleCore", new Rect(point.X, point.Y, 40, 24));
        Check(node, "GetClickablePointCore", new System.Windows.Point(point.X + 20, point.Y + 12));
        Call(node, "SetFocusCore");
        Call(node, "OnFocusChanged");
        Call(node, "OnChildrenChanged");
        var mutation = Data(("id", 2), ("attributes", Data(("name", "Updated"))));
        Call(node, "Update", mutation);
        Check(node, "GetNameCore", "Updated");

        var fresh = Call(Resolve("AccessibilityTree"), ".ctor", owner, "independent")!;
        Call(fresh, "UpdateLayout", layout, new List<IDictionary<string, IValue>> { update });
        Call(fresh, "UpdateFocus", focus, new List<IDictionary<string, IValue>> { update });
        var freshNode = Call(fresh, "GetFocusedNode")!;
        Check(freshNode, "get_Name", "Button");
        Call(fresh, "UpdateNodes", Data(("nodes", Items(mutation))));
        Check(freshNode, "get_Name", "Updated");
        Call(fresh, "RemoveNode", Call(fresh, "GetRootNode"));
        Check(fresh, "GetFocusedNode", null);
        Call(fresh, "Update", Data(("events", Items(layout)), ("updates", Items(update))));
        if (Call(fresh, "GetRootNode") == null) throw new InvalidDataException("Reinsert tree");
        var independent = Call(Resolve("BrowserAutomationPeer"), ".ctor", owner)!;
        Call(independent, "OnAccessibilityTreeChange", "fixture", change);
        if (((IList)Call(independent, "GetChildrenCore")!).Count != 1) throw new InvalidDataException("Peer update");
        var ownerField = handler.GetType().GetField("owner", flags)!;
        if (!ReferenceEquals(ownerField.GetValue(handler), owner)) throw new InvalidDataException("Accessibility handler owner");
        Record(ownerField);
        Call(handler, "set_AutomationPeer", independent);
        Check(handler, "get_AutomationPeer", independent);
        owner.GetType().GetProperty("AccessibilityHandler", flags)!.SetValue(owner, handler);
        Check(owner, "OnCreateAutomationPeer", independent);
        Call(handler, "OnAccessibilityTreeChange", Value(Data(("ax_tree_id", "replacement-fixture"),
            ("events", Items(layout)), ("updates", Items(update)))));
        if (((IList)Call(independent, "GetChildrenCore")!).Count != 2 || ((IList)Call(peer, "GetChildrenCore")!).Count != 1)
            throw new InvalidDataException("Accessibility updates reached the wrong peer");
        Record(handler.GetType().GetProperty("AutomationPeer", flags)!);
    }
}
#endif
