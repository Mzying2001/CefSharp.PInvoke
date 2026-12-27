using System.Collections;
using System.Reflection;
using System.Text.Json;

internal static class BindingMemberProbe
{
    public sealed class Fixture
    {
        public int Number = 3;
        public string Label { get; set; } = "initial";
    }

    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var rows = new List<object>();
        Type Resolve(string name) => assembly.GetType("CefSharp." + name, true)!;
        object? Invoke(MethodBase m, object? target, params object?[] args)
        {
            var result = m is ConstructorInfo ctor ? ctor.Invoke(args) : m.Invoke(target, args);
            rows.Add(new { type = m.DeclaringType!.FullName, m.Name, id = $"CefSharp/0x{m.MetadataToken:x8}" });
            return result;
        }
        object? Get(object target, string name) => Invoke(target.GetType().GetProperty(name)!.GetMethod!, target);
        void Change(object target, string name, object value)
        {
            Invoke(target.GetType().GetProperty(name)!.SetMethod!, target, value);
            if (!Equals(Get(target, name), value)) throw new InvalidDataException(name);
        }

        var fixture = new Fixture();
        var info = Resolve("ModelBinding.BindingMemberInfo");
        var members = ((IEnumerable)Invoke(info.GetMethod("Collect")!, null, typeof(Fixture))!).Cast<object>().ToArray();
        if (members.Length != 2) throw new InvalidDataException("Member count");
        foreach (var member in members)
        {
            var original = (MemberInfo)Invoke(info.GetMethod("op_Implicit")!, null, member)!;
            var ctor = info.GetConstructor([original is FieldInfo ? typeof(FieldInfo) : typeof(PropertyInfo)])!;
            var copy = Invoke(ctor, null, original)!;
            if (!Equals(Get(copy, "Name"), original.Name) ||
                !Equals(Get(copy, "Type"), original is FieldInfo ? typeof(int) : typeof(string)))
                throw new InvalidDataException(original.Name);
            Invoke(info.GetMethod("SetValue")!, copy, fixture, original is FieldInfo ? 17 : "bound");
        }
        if (fixture.Number != 17 || fixture.Label != "bound") throw new InvalidDataException("Member assignment");

        var converter = Resolve("JavascriptBinding.CamelCaseJavascriptNameConverter");
        var binderType = Resolve("ModelBinding.DefaultBinder");
        var binder = Invoke(binderType.GetConstructors().Single(), null, Invoke(converter.GetConstructor(Type.EmptyTypes)!, null))!;
        var data = new Dictionary<string, object> { ["number"] = 13, ["label"] = "example" };
        var model = (Fixture)Invoke(binderType.GetMethod("Bind")!, binder, data, typeof(Fixture))!;
        if (model.Number != 13 || model.Label != "example") throw new InvalidDataException("Object binding");
        var list = (List<int>)Invoke(binderType.GetMethod("Bind")!, binder, new object[] { 3, 5 }, typeof(List<int>))!;
        if (!list.SequenceEqual(new[] { 3, 5 })) throw new InvalidDataException("List binding");

        object Create(string name) => Invoke(Resolve("Internals.Javascript" + name).GetConstructor(Type.EmptyTypes)!, null)!;
        var obj = Create("Object");
        var method = Create("Method");
        var property = Create("Property");
        Change(obj, "RootObject", true);
        Change(obj, "Value", fixture);
        Change(obj, "Binder", binder);
        var interceptor = DispatchProxy.Create(obj.GetType().GetProperty("MethodInterceptor")!.PropertyType, typeof(ControlProbe.Handler));
        Change(obj, "MethodInterceptor", interceptor);
        Change(property, "JsObject", obj);
        Change(property, "PropertyValue", fixture.Label);
        Change(property, "SetValue", (Action<object, object>)((target, value) => ((Fixture)target).Number = (int)value));
        Change(property, "GetValue", (Func<object, object>)(target => ((Fixture)target).Number));
        ((Action<object, object>)Get(property, "SetValue")!)(fixture, 61);
        if (!Equals(((Func<object, object>)Get(property, "GetValue")!)(fixture), 61)) throw new InvalidDataException("Property");
        Change(method, "Function", (Func<object, object[], object>)((target, args) => ((Fixture)target).Number + (int)args[0]));
        Change(method, "HasParamArray", true);
        Change(method, "ParameterCount", 1);
        Change(method, "ReturnType", typeof(int));
        Change(method, "Parameters", Activator.CreateInstance(method.GetType().GetProperty("Parameters")!.PropertyType)!);
        if (!Equals(((Func<object, object[], object>)Get(method, "Function")!)(fixture, [2]), 63)) throw new InvalidDataException("Function");
        foreach (var (name, value) in new[] { ("Methods", method), ("Properties", property) })
        {
            ((IList)Get(obj, name)!).Add(value);
            if (((IList)Get(obj, name)!)[0] != value) throw new InvalidDataException(name);
        }
        foreach (var target in new[] { obj, method, property })
        {
            var text = Invoke(target.GetType().GetMethod("ToString", Type.EmptyTypes)!, target);
            if (!Equals(text, target == obj ? fixture.ToString() : target.GetType().FullName))
                throw new InvalidDataException("Description");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
