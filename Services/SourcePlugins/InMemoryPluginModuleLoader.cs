#nullable enable
using System;
using System.Collections.Generic;
using Jint;
using Jint.Runtime.Modules;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>
/// 严格纯内存 ES Module 加载器：仅允许解析预扫描进内存的插件内部相对路径模块，
/// 彻底阻断文件系统访问、裸模块名与目录穿越。
/// </summary>
internal sealed class InMemoryPluginModuleLoader(
    IReadOnlyDictionary<string, Prepared<Acornima.Ast.Module>> preparedModules) : IModuleLoader
{
    private readonly IReadOnlyDictionary<string, Prepared<Acornima.Ast.Module>> _modules = preparedModules;

    public ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest moduleRequest)
    {
        string specifier = (moduleRequest.Specifier ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(specifier) ||
            specifier.Contains("://", StringComparison.Ordinal) ||
            specifier.Contains('\\') ||
            specifier.Contains(':'))
        {
            throw new WebDavException("PluginInvalid");
        }

        string candidate;
        if (string.IsNullOrEmpty(referencingModuleLocation))
        {
            // Root entry import from host.
            candidate = NormalizeVirtualPath("/", specifier);
        }
        else
        {
            if (!specifier.StartsWith("./", StringComparison.Ordinal) &&
                !specifier.StartsWith("../", StringComparison.Ordinal))
            {
                throw new WebDavException("PluginInvalid");
            }
            int slash = referencingModuleLocation.LastIndexOf('/');
            string baseDir = slash >= 0 ? referencingModuleLocation[..(slash + 1)] : "/";
            candidate = NormalizeVirtualPath(baseDir, specifier);
        }

        if (_modules.ContainsKey(candidate))
            return new ResolvedSpecifier(moduleRequest, candidate, null, SpecifierType.RelativeOrAbsolute);
        if (_modules.ContainsKey(candidate + ".js"))
            return new ResolvedSpecifier(moduleRequest, candidate + ".js", null, SpecifierType.RelativeOrAbsolute);
        if (_modules.ContainsKey(candidate + ".mjs"))
            return new ResolvedSpecifier(moduleRequest, candidate + ".mjs", null, SpecifierType.RelativeOrAbsolute);

        throw new WebDavException("PluginInvalid");
    }

    public Jint.Runtime.Modules.Module LoadModule(Engine engine, ResolvedSpecifier resolved)
    {
        if (!_modules.TryGetValue(resolved.Key, out var prepared))
            throw new WebDavException("PluginInvalid");
        return ModuleFactory.BuildSourceTextModule(engine, in prepared);
    }

    internal static string NormalizeVirtualPath(string baseDir, string relative)
    {
        string combined = relative.StartsWith('/') ? relative : baseDir + relative;
        string[] parts = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count == 0)
                    throw new WebDavException("PluginInvalid");
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        return "/" + string.Join('/', stack);
    }
}
