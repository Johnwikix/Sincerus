using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;
using Product = WinUIMusicPlayer.App;

internal sealed partial class TestApp
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class OfflineServices : IServiceProvider
    {
        private readonly Dictionary<Type, object> _instances = [];

        public T Add<T>(T instance) where T : notnull
        {
            _instances[typeof(T)] = instance;
            return instance;
        }

        public object? GetService(Type serviceType)
        {
            if (_instances.TryGetValue(serviceType, out var value)) return value;
            if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>))
            {
                return Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(serviceType.GetGenericArguments()));
            }
            return null;
        }
    }

    private static T CreateModel<T>() where T : class
    {
        // Only inert playback, shell and remote clients may be left without initialization. The real
        // library, publisher and projection are required to be registered before creating the view.
        var constructor = typeof(T).GetConstructors().Single();
        object? Resolve(ParameterInfo parameter)
        {
            var type = parameter.ParameterType;
            var service = Host.GetService(type);
            if (service is not null) return service;
            if (parameter.HasDefaultValue) return parameter.DefaultValue;
            return type.IsInterface ? null : RuntimeHelpers.GetUninitializedObject(type);
        }
        return Host.Add((T)constructor.Invoke(constructor.GetParameters().Select(Resolve).ToArray()));
    }

    private void SelectOffline(DiscoverSourceOption option)
    {
        Set(Model, "_suppressSelectionReload", true);
        try
        {
            Model.SelectedSource = option;
            Invoke(Model, "RebuildScopeOptions");
            Invoke(Model, "NotifyContentState");
        }
        finally
        {
            Set(Model, "_suppressSelectionReload", false);
        }
    }

    private static object? Invoke(object target, string name, params object?[] args) =>
        (target.GetType().GetMethod(name, InstanceMembers) ?? throw new MissingMethodException(name)).Invoke(target, args);

    private static void Set(object target, string name, object? value)
    {
        Type type = target.GetType();
        var property = type.GetProperty(name, InstanceMembers);
        if (property?.GetSetMethod(true) is not null)
        {
            property.SetValue(target, value);
            return;
        }
        var field = type.GetField(name, InstanceMembers) ?? type.GetField($"<{name}>k__BackingField", InstanceMembers);
        (field ?? throw new MissingFieldException(type.FullName, name)).SetValue(target, value);
    }

    private static IEnumerable<FrameworkElement> Visible(DependencyObject root)
    {
        if (root is FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible) yield break;
            yield return element;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            foreach (var child in Visible(VisualTreeHelper.GetChild(root, i))) yield return child;
        }
    }

    private static void Log(string message) => Program.Log(message);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Log("PASS " + label);
    }
}
