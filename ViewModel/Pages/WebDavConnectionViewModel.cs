using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

using PluginFolderBrowser = System.Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task<System.Collections.Generic.List<WinUIMusicPlayer.Services.RemoteSources.RemoteTreeEntry>>>;

namespace WinUIMusicPlayer.ViewModel;

public sealed record SourceConfigChoiceItem(string Value, string Label);

public sealed partial class SourceConfigFieldItemViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private bool _initializing;

    public SourceConfigFieldDefinition Definition { get; }
    public string Key => Definition.Key;
    public SourceConfigFieldType FieldType => Definition.Type;
    public string Label { get; }
    public string Placeholder { get; }
    public bool IsReadOnly { get; }
    public bool IsRequired => Definition.Required;
    public bool HasSavedSecret { get; }
    public double Min => Definition.Min ?? double.MinValue;
    public double Max => Definition.Max ?? double.MaxValue;
    public double Step => Definition.Step ?? 1.0;
    public IReadOnlyList<SourceConfigChoiceItem> ChoiceItems { get; }

    public bool IsVisible { get; set => SetProperty(ref field, value); } = true;

    public string TextValue
    {
        get;
        set
        {
            if (SetProperty(ref field, value ?? "") && !_initializing)
                _onChanged();
        }
    } = "";

    public bool BoolValue
    {
        get;
        set
        {
            if (SetProperty(ref field, value) && !_initializing)
                _onChanged();
        }
    }

    public double NumberValue
    {
        get;
        set
        {
            double normalized = double.IsFinite(value) ? value : field;
            if (Definition.Min.HasValue) normalized = Math.Max(Definition.Min.Value, normalized);
            if (Definition.Max.HasValue) normalized = Math.Min(Definition.Max.Value, normalized);
            if (SetProperty(ref field, normalized) && !_initializing)
                _onChanged();
        }
    }

    public SourceConfigChoiceItem? SelectedChoice
    {
        get;
        set
        {
            if (SetProperty(ref field, value) && !_initializing)
                _onChanged();
        }
    }

    public string EffectiveStringValue => FieldType switch
    {
        SourceConfigFieldType.Toggle => BoolValue ? "true" : "false",
        SourceConfigFieldType.Choice => SelectedChoice?.Value ?? "",
        SourceConfigFieldType.Number => NumberValue.ToString(CultureInfo.InvariantCulture),
        _ => TextValue.Trim()
    };

    public SourceConfigFieldItemViewModel(
        SourceConfigFieldDefinition definition,
        string? culture,
        string? initialValue,
        bool isExistingSource,
        bool hasSavedSecret,
        Action onChanged)
    {
        Definition = definition;
        _onChanged = onChanged;
        HasSavedSecret = hasSavedSecret;
        Label = definition.ResolveLabel(culture);
        IsReadOnly = isExistingSource && definition.ImmutableAfterCreate && definition.Type != SourceConfigFieldType.Secret;
        Placeholder = definition.Type == SourceConfigFieldType.Secret && hasSavedSecret
            ? ToolUtils.GetString("SourcePluginSecretSavedPlaceholder")
            : definition.Placeholder ?? "";

        if (definition.Type == SourceConfigFieldType.Choice && definition.Options is { Count: > 0 })
        {
            var list = new List<SourceConfigChoiceItem>(definition.Options.Count);
            foreach (var opt in definition.Options)
                list.Add(new SourceConfigChoiceItem(opt.Value, opt.ResolveLabel(culture)));
            ChoiceItems = list;
        }
        else
        {
            ChoiceItems = [];
        }

        _initializing = true;
        string effective = initialValue ?? definition.DefaultValue ?? "";
        switch (definition.Type)
        {
            case SourceConfigFieldType.Toggle:
                BoolValue = effective.Equals("true", StringComparison.OrdinalIgnoreCase) || effective == "1";
                break;
            case SourceConfigFieldType.Choice:
                SelectedChoice = ChoiceItems.FirstOrDefault(c => string.Equals(c.Value, effective, StringComparison.OrdinalIgnoreCase))
                    ?? ChoiceItems.FirstOrDefault();
                break;
            case SourceConfigFieldType.Number:
                NumberValue = double.TryParse(effective, CultureInfo.InvariantCulture, out double num)
                    ? num
                    : definition.Min ?? 0;
                break;
            case SourceConfigFieldType.Secret:
                TextValue = "";
                break;
            default:
                TextValue = effective;
                break;
        }
        _initializing = false;
    }

    public void ClearSecret()
    {
        if (FieldType != SourceConfigFieldType.Secret) return;
        _initializing = true;
        TextValue = "";
        _initializing = false;
    }
}

/// <summary>连接对话框的短生命周期表单；关闭时清除密码并取消连接请求。</summary>
public partial class WebDavConnectionViewModel : ObservableObject, IDisposable
{
    private readonly WebDavTransport transport;
    private readonly WebDavLibraryService library;
    private readonly WebDavSource? original;
    private readonly bool _hasLinkedOnlineItems;
    private readonly string? _providerId;
    private readonly MusicSourceProviderDescriptor? _pluginDescriptor;
    private readonly CancellationTokenSource _stop;
    private bool _disposed;
    private WebDavConnection? _tested;
    private bool _catalogTested;
    private bool _pluginTested;
    private PluginFolderBrowser? _browseFolders;
    private CancellationTokenSource? _requestCancel;
    private CancellationTokenSource _treeCancel;
    private readonly HashSet<string> _savedRoots;
    private readonly HashSet<Task> _treeLoads = [];
    private int _revision;
    private WebDavCertificate? _certificate;
    private WebDavCertificateTrust? _trust;

    public WebDavConnectionViewModel(WebDavTransport transport, WebDavLibraryService library, WebDavSource? original = null,
        RemoteSourceKind kind = RemoteSourceKind.WebDav)
        : this(transport, library, original, kind, original?.ProviderId)
    {
    }

    public WebDavConnectionViewModel(WebDavTransport transport, WebDavLibraryService library, WebDavSource? original,
        RemoteSourceKind kind, string? providerId)
        : this(transport, library, original, kind, providerId, null)
    {
    }

    internal WebDavConnectionViewModel(WebDavTransport transport, WebDavLibraryService library, WebDavSource? original,
        RemoteSourceKind kind, string? providerId, IReadOnlySet<string>? savedSecretKeys, bool hasLinkedOnlineItems = false)
    {
        this.transport = transport;
        this.library = library;
        this.original = original;
        _hasLinkedOnlineItems = hasLinkedOnlineItems;
        Kind = original?.Kind ?? kind;
        _providerId = Kind == RemoteSourceKind.Plugin
            ? (string.IsNullOrWhiteSpace(providerId) ? original?.EffectiveProviderId : providerId.Trim())
            : BuiltInSourceProviderIds.FromKind(Kind);
        _pluginDescriptor = Kind == RemoteSourceKind.Plugin ? library.GetProviderDescriptor(_providerId) : null;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(library.StoppingToken);
        _treeCancel = CancellationTokenSource.CreateLinkedTokenSource(library.StoppingToken);
        _savedRoots = new(original?.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [], StringComparer.Ordinal);
        Name = original?.Name ?? "";
        Address = original?.BaseUri ?? "";
        _trust = string.IsNullOrEmpty(original?.TrustedCertificateSha256) ? null
            : new(original.TrustedCertificateOrigin, original.TrustedCertificateSha256);
        UserName = original?.UserName ?? "";
        ScanOnStartup = original?.ScanOnStartup ?? false;
        ReadMetadata = original?.ReadMetadata ?? true;
        Enabled = original?.Enabled ?? true;
        ShowInHome = original?.ShowInHome ?? true;
        IncludeInGlobalSearch = original?.IncludeInGlobalSearch ?? true;
        ResolverPriority = original?.ResolverPriority ?? 0;

        if (IsPlugin) InitializePluginFields(savedSecretKeys);
    }

    private ISourceAccount? Account => _pluginDescriptor?.Permissions.Account;
    private string _accountIdentity = "";
    private bool _hasGrant, _signedOut;
    private SourceAccountGrant? _draftGrant;
    private bool _clearGrant;

    public bool SupportsAccount => Account != null;
    public bool HasAccount => _accountIdentity.Length > 0 && !_signedOut;
    public string AccountHint => Account is not { } account ? "" : string.Format(
        ToolUtils.GetString(!HasAccount ? "SourceAccountGuest" : _hasGrant ? "SourceAccountActive" : "SourceAccountRenew"),
        account.Origin, _accountIdentity);

    public string AccountQr { get; private set => SetProperty(ref field, value); } = "";
    public bool SigningIn { get; private set => SetProperty(ref field, value); }

    private void AccountChanged()
    {
        OnPluginFieldChanged();
        OnPropertyChanged(nameof(HasAccount));
        OnPropertyChanged(nameof(AccountHint));
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (!CanSubmit || Account is not { } account) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _requestCancel = cancel;
        int revision = _revision;
        IsConnecting = true;
        SigningIn = true;
        Status = ToolUtils.GetString("WebDavConnecting");
        try
        {
            var grant = await account.SignInAsync(_accountIdentity, (url, confirm) =>
            {
                if (_disposed || revision != _revision || cancel.IsCancellationRequested) return;
                AccountQr = url ?? "";
                Status = ToolUtils.GetString(confirm ? "SourceAccountConfirm" : "SourceAccountScan");
            }, cancel.Token);
            if (_disposed || revision != _revision || cancel.IsCancellationRequested) return;
            _requestCancel = null;
            _draftGrant = grant;
            _accountIdentity = grant.Identity;
            _hasGrant = true;
            _signedOut = false;
            _clearGrant = false;
            AccountChanged();
            Status = ToolUtils.GetString("SourceAccountTest");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (!_disposed && revision == _revision) Status = "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed && revision == _revision)
                Status = ex is WebDavException { Code: "AccountQrExpired" }
                    ? ToolUtils.GetString("SourceAccountExpired")
                    : WebDavText.Error(ex is WebDavException dav ? dav.Code : "ConnectionFailed");
        }
        finally
        {
            AccountQr = "";
            SigningIn = false;
            _requestCancel = null;
            IsConnecting = false;
        }
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        if (SigningIn) _requestCancel?.Cancel();
    }

    [RelayCommand]
    private void SignOut()
    {
        if (!CanSubmit || !HasAccount) return;
        _draftGrant = null;
        _hasGrant = false;
        _signedOut = true;
        _clearGrant = true;
        if (original == null) _accountIdentity = "";
        AccountChanged();
        Status = ToolUtils.GetString("SourceAccountTest");
    }

    public RemoteSourceKind Kind { get; }
    public string? ProviderId => _providerId;
    public bool IsWebDav => Kind == RemoteSourceKind.WebDav;
    public bool ShowAccountConfirmation => IsOnDemand && _hasLinkedOnlineItems &&
        (_draftGrant != null || _clearGrant || PluginFields.Any(item => item.FieldType == SourceConfigFieldType.Secret && !string.IsNullOrEmpty(item.TextValue)));
    public bool ConfirmSameAccount { get; set => SetProperty(ref field, value); }
    public bool IsPlugin => Kind == RemoteSourceKind.Plugin;
    public bool IsBuiltIn => !IsPlugin;
    public bool IsOnDemand => IsPlugin && _pluginDescriptor?.CatalogMode == SourceCatalogMode.OnDemand;
    public bool IsStreamResolver => IsPlugin && (_pluginDescriptor?.CatalogMode == SourceCatalogMode.Resolver || _pluginDescriptor?.Capabilities.EffectiveOnDemand.UrlResolver == true);
    public bool IsOnDemandOrResolver => IsPlugin && _pluginDescriptor?.CatalogMode is SourceCatalogMode.OnDemand or SourceCatalogMode.Resolver;
    public bool ShowScanOnStartup => !IsOnDemandOrResolver;
    public bool SupportsFolderTree => IsWebDav || (IsPlugin && _pluginDescriptor?.CatalogMode == SourceCatalogMode.Tree);
    public bool ShowReadMetadata => IsWebDav || (IsPlugin && _pluginDescriptor?.CatalogMode == SourceCatalogMode.Tree && _pluginDescriptor.Capabilities.RangeMetadataProbe);
    public bool IsIdentityReadOnly => !IsWebDav && original is not null;
    public bool HasPluginPermissions => IsPlugin && _pluginDescriptor is not null;
    public bool IsPermissionReviewRequired => IsPlugin && original is not null &&
        library.GetSourceHealth(original) == SourcePluginHealthState.PendingPermissionReview;
    public string PluginPermissionsSummary { get; private set; } = "";
    public ObservableCollection<SourceConfigFieldItemViewModel> PluginFields { get; } = [];

    public string SourceName => WebDavText.SourceName(Kind, _providerId);
    public string HelpText
    {
        get
        {
            if (IsPlugin)
            {
                string? desc = _pluginDescriptor?.ResolveLocalizedDescription(AppData.SystemLanguage ?? CultureInfo.CurrentUICulture.Name);
                return !string.IsNullOrWhiteSpace(desc) ? desc : ToolUtils.GetString("SourcePluginHelpFallback");
            }
            return ToolUtils.GetString(Kind switch
            {
                RemoteSourceKind.WebDav => "WebDavConnectionHelp",
                RemoteSourceKind.FeiNiu => "MusicSourcesFeiNiuHelp",
                _ => "MusicSourcesServerHelp"
            });
        }
    }
    public string AddressHeader => ToolUtils.GetString(IsWebDav ? "WebDavAddress" : "MusicSourcesServerAddress");
    public string ConnectLabel => ToolUtils.GetString(SupportsFolderTree ? "WebDavConnectButton" : "MusicSourcesTestConnection");
    public string ScanOnStartupLabel => ToolUtils.GetString(SupportsFolderTree ? "WebDavScanOnStartup" : "MusicSourcesSyncOnStartup");
    public string Name { get; set => SetProperty(ref field, value); }
    public string Address
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            _trust = null;
            InvalidateConnection();
        }
    }
    public string UserName { get; set { if (SetProperty(ref field, value)) InvalidateConnection(); } }
    public string Password { get; set { if (SetProperty(ref field, value) && !_disposed) InvalidateConnection(); } } = "";
    public bool ScanOnStartup { get; set => SetProperty(ref field, value); }
    public bool ReadMetadata { get; set => SetProperty(ref field, value); }
    public bool Enabled { get; set => SetProperty(ref field, value); }
    public bool ShowInHome { get; set => SetProperty(ref field, value); } = true;
    public bool IncludeInGlobalSearch { get; set => SetProperty(ref field, value); } = true;
    public double ResolverPriority
    {
        get;
        set
        {
            double normalized = double.IsFinite(value) ? Math.Clamp(Math.Truncate(value), 0, 999) : field;
            if (!SetProperty(ref field, normalized) && normalized != value)
                OnPropertyChanged();
        }
    }
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public bool HasCertificate => _certificate is not null;
    public bool HasTrustedCertificate => _trust is not null;
    public string CertificateDetails { get; private set => SetProperty(ref field, value); } = "";
    public bool IsConnecting
    {
        get;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(CanSubmit));
            TrustCertificateCommand.NotifyCanExecuteChanged();
            ForgetCertificateCommand.NotifyCanExecuteChanged();
        }
    }
    public bool CanSubmit => !_disposed && !IsConnecting && (!IsPlugin || _pluginDescriptor is { Status: MusicSourceProviderStatus.Ready });
    public ObservableCollection<WebDavTreeItem> Folders { get; } = [];
    public bool HasFolders => Folders.Count != 0;

    private void InitializePluginFields(IReadOnlySet<string>? savedSecretKeys)
    {
        if (_pluginDescriptor is null)
        {
            Status = WebDavText.Error("PluginMissing");
            return;
        }
        if (_pluginDescriptor.Status != MusicSourceProviderStatus.Ready)
        {
            Status = WebDavText.Error(WebDavLibraryService.MapHealthErrorCode(
                _pluginDescriptor.Status == MusicSourceProviderStatus.Quarantined
                    ? SourcePluginHealthState.PluginQuarantined
                    : _pluginDescriptor.Status == MusicSourceProviderStatus.DeferredFeature
                        ? SourcePluginHealthState.DeferredFeature
                        : SourcePluginHealthState.PluginInvalid));
        }

        string culture = AppData.SystemLanguage ?? CultureInfo.CurrentUICulture.Name;
        var savedConfig = SourceConfigJson.ParseStringMap(original?.ProviderConfigJson);

        if (Account is { } account)
        {
            _accountIdentity = savedConfig.GetValueOrDefault(account.IdentityField)?.Trim() ?? "";
            _hasGrant = savedSecretKeys?.Contains(account.Slot) == true;
            _signedOut = savedConfig.ContainsKey("@signedOut");
        }

        foreach (var field in _pluginDescriptor.ConfigFields)
        {
            if (Account?.IdentityField == field.Key) continue;
            string? initialVal = null;
            if (original is not null)
            {
                if (field.Type == SourceConfigFieldType.Url && string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase))
                    initialVal = original.BaseUri;
                else if (savedConfig.TryGetValue(field.Key, out var val))
                    initialVal = val;
            }
            var item = new SourceConfigFieldItemViewModel(
                field,
                culture,
                initialVal,
                isExistingSource: original is not null,
                hasSavedSecret: field.Type == SourceConfigFieldType.Secret && savedSecretKeys?.Contains(field.Key) == true,
                onChanged: OnPluginFieldChanged);
            PluginFields.Add(item);
        }

        UpdatePluginFieldVisibility();
        PluginPermissionsSummary = BuildPluginPermissionsSummary(_pluginDescriptor.Permissions);
    }

    private void OnPluginFieldChanged()
    {
        if (_disposed) return;
        ConfirmSameAccount = false;
        OnPropertyChanged(nameof(ShowAccountConfirmation));
        UpdatePluginFieldVisibility();
        if (GetPluginBaseUriField() is { } baseUriField &&
            !string.Equals(baseUriField.EffectiveStringValue, _trust?.Origin, StringComparison.OrdinalIgnoreCase))
        {
            _trust = null;
        }
        InvalidateConnection();
    }

    private void UpdatePluginFieldVisibility()
    {
        var values = new Dictionary<string, string>(PluginFields.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var field in PluginFields)
            values[field.Key] = field.EffectiveStringValue;
        foreach (var field in PluginFields)
            field.IsVisible = field.Definition.VisibleWhen?.IsSatisfied(values) ?? true;
    }

    private SourceConfigFieldItemViewModel? GetPluginBaseUriField()
    {
        foreach (var field in PluginFields)
            if (field.FieldType == SourceConfigFieldType.Url && string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase))
                return field;
        return null;
    }

    private static string BuildPluginPermissionsSummary(MusicSourcePermissions permissions)
    {
        var lines = new List<string>(4);
        if (permissions.Account is { } account)
        {
            lines.Add("• " + string.Format(ToolUtils.GetString("SourceAccountPermission"), account.Origin));
            if (account.CanAddToPlaylist) lines.Add("• " + ToolUtils.GetString("SourceAccountPlaylist"));
        }
        if (permissions.UsesUserBaseUri)
            lines.Add("• " + ToolUtils.GetString("SourcePluginPermissionsUserServer"));
        if (permissions.Hosts.Count > 0)
            lines.Add("• " + string.Format(ToolUtils.GetString("SourcePluginPermissionsHosts"), string.Join(", ", permissions.Hosts)));
        if (permissions.AllowPrivateNetwork)
            lines.Add("• " + ToolUtils.GetString("SourcePluginPermissionsPrivateNetwork"));
        if (permissions.AllowCrossOriginMediaRedirects)
            lines.Add("• " + ToolUtils.GetString("SourcePluginPermissionsMediaRedirects"));
        return string.Join("\n", lines);
    }

    private void InvalidateConnection()
    {
        _revision++;
        _requestCancel?.Cancel();
        var previousTreeCancel = _treeCancel;
        previousTreeCancel.Cancel();
        if (_treeLoads.Count == 0) previousTreeCancel.Dispose();
        else _ = DisposeTreeCancelAfterLoadsAsync(previousTreeCancel, [.. _treeLoads]);
        _treeCancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _tested = null;
        _catalogTested = false;
        _pluginTested = false;
        _browseFolders = null;
        SetCertificate(null);
        Folders.Clear();
        OnPropertyChanged(nameof(HasFolders));
        Status = "";
        OnPropertyChanged(nameof(HasTrustedCertificate));
        ForgetCertificateCommand.NotifyCanExecuteChanged();
    }
    private static async Task DisposeTreeCancelAfterLoadsAsync(CancellationTokenSource cancel, Task[] loads)
    {
        try { await Task.WhenAll(loads); }
        catch (OperationCanceledException) { }
        catch { /* 目录加载入口已报告错误，清理仍须继续。 */ }
        finally { cancel.Dispose(); }
    }
    private void SetCertificate(WebDavCertificate? certificate)
    {
        _certificate = certificate;
        CertificateDetails = certificate is null ? "" : string.Format(ToolUtils.GetString("WebDavCertificateDetails"),
            certificate.Origin, certificate.Subject, certificate.Issuer, certificate.NotBefore.LocalDateTime,
            certificate.NotAfter.LocalDateTime, certificate.Sha256,
            string.Join("\n", new[]
            {
                certificate.NameMismatch ? ToolUtils.GetString("WebDavCertificateNameMismatch") : "",
                certificate.ChainErrors ? ToolUtils.GetString("WebDavCertificateChainError") : "",
                !certificate.CanTrust ? ToolUtils.GetString("WebDavCertificateExpired") : ""
            }).Trim());
        OnPropertyChanged(nameof(HasCertificate));
        TrustCertificateCommand.NotifyCanExecuteChanged();
    }
    private WebDavConnection Connection()
    {
        var root = WebDavTransport.NormalizeRoot(Address);
        string password = Password;
        if (original is not null && password.Length == 0 && UserName.Length != 0)
        {
            if (original.UserName != UserName || root.AbsoluteUri != WebDavTransport.NormalizeRoot(original.BaseUri).AbsoluteUri)
                throw new WebDavException("AuthenticationRequired");
            password = library.Connect(original).Password;
        }
        return new(root, UserName, password, _trust);
    }

    private (WebDavSource Draft, Dictionary<string, string> Secrets) BuildPluginDraft()
    {
        if (_pluginDescriptor is null) throw new WebDavException("PluginMissing");
        var config = new Dictionary<string, string>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        string baseUri = "";
        if (Account is { } account)
        {
            if (HasAccount && !_hasGrant) throw new WebDavException("AuthenticationFailed");
            config[account.IdentityField] = _accountIdentity;
            if (_signedOut && _accountIdentity.Length > 0) config["@signedOut"] = "1";
            if (_draftGrant != null || _clearGrant) secrets[account.Slot] = _draftGrant?.Value ?? "";
        }

        foreach (var field in PluginFields)
        {
            if (field.FieldType == SourceConfigFieldType.Secret)
            {
                if (!string.IsNullOrEmpty(field.TextValue))
                    secrets[field.Key] = field.TextValue;
            }
            else if (field.FieldType == SourceConfigFieldType.Url && string.Equals(field.Key, "baseUri", StringComparison.OrdinalIgnoreCase))
            {
                baseUri = field.EffectiveStringValue;
                if (baseUri.Length > 0) baseUri = WebDavTransport.NormalizeRoot(baseUri).AbsoluteUri;
                config[field.Key] = baseUri;
            }
            else
            {
                config[field.Key] = field.EffectiveStringValue;
            }
        }

        var draft = new WebDavSource
        {
            Id = original?.Id ?? 0,
            Kind = RemoteSourceKind.Plugin,
            ProviderId = _pluginDescriptor.Id,
            Name = Name.Trim(),
            BaseUri = baseUri,
            UserName = original?.UserName ?? "",
            CredentialKey = original?.CredentialKey ?? Guid.NewGuid().ToString("N"),
            Enabled = Enabled,
            ScanOnStartup = !IsOnDemandOrResolver && ScanOnStartup,
            ReadMetadata = ReadMetadata,
            ShowInHome = ShowInHome,
            IncludeInGlobalSearch = IncludeInGlobalSearch,
            ResolverPriority = (int)ResolverPriority,
            TrustedCertificateOrigin = _trust?.Origin ?? "",
            TrustedCertificateSha256 = _trust?.Sha256 ?? "",
            ProviderConfigJson = SourceConfigJson.SerializeStringMap(config),
            ApprovedPermissionsHash = _pluginDescriptor.PermissionsHash
        };
        return (draft, secrets);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (_disposed || IsConnecting) return;
        int revision = _revision;
        using var requestCancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _requestCancel = requestCancel;
        IsConnecting = true;
        try
        {
            _tested = null;
            _catalogTested = false;
            _pluginTested = false;
            _browseFolders = null;
            SetCertificate(null);
            Folders.Clear();
            OnPropertyChanged(nameof(HasFolders));
            Status = ToolUtils.GetString("WebDavConnecting");

            if (IsPlugin)
            {
                var (draft, secrets) = BuildPluginDraft();
                if (SupportsFolderTree)
                {
                    var browse = await library.OpenPluginFolderBrowserAsync(draft, secrets, requestCancel.Token);
                    if (_disposed || revision != _revision) return;
                    var root = new WebDavTreeItem("/", ToolUtils.GetString("WebDavEntireRoot"), true)
                    {
                        IsScanRoot = original is null || _savedRoots.Count == 0 || HasSavedPluginRoot("/"),
                        IsExpanded = true
                    };
                    await LoadPluginChildrenCoreAsync(root, browse, requestCancel.Token);
                    if (original is not null) await RevealSavedPluginRootsAsync(root, browse, requestCancel.Token);
                    if (_disposed || revision != _revision) return;
                    Folders.Add(root);
                    RefreshSelection();
                    OnPropertyChanged(nameof(HasFolders));
                    _browseFolders = browse;
                    _pluginTested = true;
                    Status = ToolUtils.GetString("WebDavConnected");
                    return;
                }

                await library.TestSourceAsync(draft, null, secrets, requestCancel.Token);
                if (_disposed || revision != _revision) return;
                _pluginTested = true;
                Status = ToolUtils.GetString("MusicSourcesTestSucceeded");
                return;
            }

            if (!IsWebDav)
            {
                await library.TestSourceAsync(CreateCatalogSource(), CatalogPassword, requestCancel.Token);
                if (_disposed || revision != _revision) return;
                _catalogTested = true;
                Status = ToolUtils.GetString("MusicSourcesTestSucceeded");
                return;
            }
            var connection = Connection();
            var davRoot = new WebDavTreeItem(connection.Root.AbsolutePath, ToolUtils.GetString("WebDavEntireRoot"), true)
            { IsScanRoot = original is null || _savedRoots.Count == 0 || HasSavedRoot(connection.Root.AbsolutePath), IsExpanded = true };
            await LoadChildrenCoreAsync(davRoot, connection, requestCancel.Token);
            if (original is not null) await RevealSavedRootsAsync(davRoot, connection, requestCancel.Token);
            if (_disposed || revision != _revision) return;
            Folders.Add(davRoot);
            RefreshSelection();
            OnPropertyChanged(nameof(HasFolders));
            _tested = connection;
            Status = ToolUtils.GetString("WebDavConnected");
        }
        catch (OperationCanceledException) { }
        catch (WebDavCertificateException ex)
        {
            if (_disposed || revision != _revision) return;
            SetCertificate(ex.Certificate);
            Status = WebDavText.Error(ex.Code);
        }
        catch (Exception ex)
        {
            if (!_disposed && revision == _revision) Status = WebDavText.Error(ex is WebDavException dav ? dav.Code : "ConnectionFailed");
        }
        finally { _requestCancel = null; IsConnecting = false; }
    }

    private bool HasSavedRoot(string href) => _savedRoots.Contains(href);

    private bool HasSavedPluginRoot(string path)
    {
        string normalized = MusicDatabaseService.NormalizePluginTreeRoot(path);
        foreach (string saved in _savedRoots)
            if (string.Equals(MusicDatabaseService.NormalizePluginTreeRoot(saved), normalized, StringComparison.Ordinal))
                return true;
        return false;
    }

    private async Task RevealSavedRootsAsync(WebDavTreeItem folder, WebDavConnection connection, CancellationToken token)
    {
        foreach (var child in folder.Children)
        {
            bool hasDescendant = false;
            foreach (var savedRoot in _savedRoots)
                if (savedRoot.StartsWith(child.Href, StringComparison.Ordinal) && savedRoot != child.Href)
                { hasDescendant = true; break; }
            child.IsScanRoot = HasSavedRoot(child.Href);
            if (!hasDescendant) continue;
            child.IsExpanded = true;
            await LoadChildrenCoreAsync(child, connection, token);
            await RevealSavedRootsAsync(child, connection, token);
        }
    }

    private async Task RevealSavedPluginRootsAsync(WebDavTreeItem folder, PluginFolderBrowser browse, CancellationToken token)
    {
        foreach (var child in folder.Children)
        {
            string normalizedChild = MusicDatabaseService.NormalizePluginTreeRoot(child.Href);
            bool hasDescendant = false;
            foreach (var savedRoot in _savedRoots)
            {
                string normalizedSaved = MusicDatabaseService.NormalizePluginTreeRoot(savedRoot);
                if (normalizedSaved.StartsWith(normalizedChild, StringComparison.Ordinal) && normalizedSaved != normalizedChild)
                { hasDescendant = true; break; }
            }
            child.IsScanRoot = HasSavedPluginRoot(child.Href);
            if (!hasDescendant) continue;
            child.IsExpanded = true;
            await LoadPluginChildrenCoreAsync(child, browse, token);
            await RevealSavedPluginRootsAsync(child, browse, token);
        }
    }

    public async Task LoadChildrenAsync(WebDavTreeItem folder)
    {
        if (_disposed || folder.IsLoaded || folder.IsLoading) return;
        int revision = _revision;
        try
        {
            Task work;
            if (IsPlugin)
            {
                if (_browseFolders is not { } browse) return;
                work = LoadPluginChildrenCoreAsync(folder, browse, _treeCancel.Token);
            }
            else
            {
                if (_tested is not { } connection) return;
                work = LoadChildrenCoreAsync(folder, connection, _treeCancel.Token);
            }
            _treeLoads.Add(work);
            try { await work; }
            finally { _treeLoads.Remove(work); }
            if (_disposed || revision != _revision) return;
            RefreshSelection();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && revision == _revision)
                Status = WebDavText.Error(ex is WebDavException dav ? dav.Code : "ConnectionFailed");
        }
    }

    private async Task LoadChildrenCoreAsync(WebDavTreeItem folder, WebDavConnection connection, CancellationToken token)
    {
        if (folder.IsLoaded || folder.IsLoading) return;
        folder.IsLoading = true;
        try
        {
            var children = new List<WebDavTreeItem>();
            await foreach (var entry in transport.ListAsync(connection, folder.Href, token))
                if (entry.IsDirectory) children.Add(new(entry.Href, entry.Name, true) { Parent = folder });
            token.ThrowIfCancellationRequested();
            foreach (var child in children) folder.Children.Add(child);
            folder.IsLoaded = true;
        }
        finally { folder.IsLoading = false; }
    }

    private async Task LoadPluginChildrenCoreAsync(WebDavTreeItem folder, PluginFolderBrowser browse, CancellationToken token)
    {
        if (folder.IsLoaded || folder.IsLoading) return;
        folder.IsLoading = true;
        try
        {
            var entries = await browse(folder.Href, token);
            token.ThrowIfCancellationRequested();
            foreach (var entry in entries)
                if (entry.IsDirectory) folder.Children.Add(new(entry.Path, entry.Name, true) { Parent = folder });
            folder.IsLoaded = true;
        }
        finally { folder.IsLoading = false; }
    }

    /// <summary>级联选择由模型维护，父节点的部分选择不会扩大持久化的扫描范围。</summary>
    public void SetSelected(WebDavTreeItem folder, bool selected)
    {
        if (_disposed) return;
        if (!selected)
        {
            // 从选中的祖先里排除一个子树时，以沿途的兄弟目录保留其余范围。
            // Roots 只表达包含关系，不能同时保留祖先根又排除其中的子目录。
            var selectedAncestor = folder.Parent;
            while (selectedAncestor is not null && !selectedAncestor.IsScanRoot) selectedAncestor = selectedAncestor.Parent;
            if (selectedAncestor is not null)
            {
                var branch = folder;
                while (branch.Parent is { } parent)
                {
                    parent.IsScanRoot = false;
                    foreach (var sibling in parent.Children)
                        if (!ReferenceEquals(sibling, branch)) sibling.IsScanRoot = true;
                    if (ReferenceEquals(parent, selectedAncestor)) break;
                    branch = parent;
                }
            }
        }
        ClearScanRoots(folder);
        folder.IsScanRoot = selected;
        RefreshSelection();
    }
    private static void ClearScanRoots(WebDavTreeItem folder)
    {
        folder.IsScanRoot = false;
        foreach (var child in folder.Children) ClearScanRoots(child);
    }
    private void RefreshSelection()
    {
        foreach (var root in Folders) RefreshSelection(root, false);
    }
    private static void RefreshSelection(WebDavTreeItem folder, bool inherited)
    {
        bool selected = inherited || folder.IsScanRoot;
        bool hasSelectedChild = false;
        foreach (var child in folder.Children)
        {
            RefreshSelection(child, selected);
            hasSelectedChild |= child.SelectionState != false;
        }
        folder.IsSelected = selected;
        folder.SelectionState = selected ? true : hasSelectedChild ? null : false;
    }
    private bool CanTrustCertificate() => !_disposed && !IsConnecting && _certificate is { CanTrust: true };
    [RelayCommand(CanExecute = nameof(CanTrustCertificate))]
    private async Task TrustCertificateAsync()
    {
        if (!CanTrustCertificate() || _certificate is not { } certificate) return;
        string rawAddress = IsPlugin ? (GetPluginBaseUriField()?.EffectiveStringValue ?? "") : Address;
        if (WebDavTransport.NormalizeRoot(rawAddress).GetLeftPart(UriPartial.Authority) != certificate.Origin) return;
        _trust = new(certificate.Origin, certificate.Sha256);
        OnPropertyChanged(nameof(HasTrustedCertificate));
        ForgetCertificateCommand.NotifyCanExecuteChanged();
        await ConnectCommand.ExecuteAsync(null);
    }
    private bool CanForgetCertificate() => !_disposed && !IsConnecting && _trust is not null;
    [RelayCommand(CanExecute = nameof(CanForgetCertificate))]
    private void ForgetCertificate()
    {
        if (!CanForgetCertificate()) return;
        _trust = null;
        InvalidateConnection();
    }

    private string? CatalogPassword => original is not null && Password.Length == 0 ? null : Password;

    private WebDavSource CreateCatalogSource() => new()
    {
        Id = original?.Id ?? 0,
        Kind = Kind,
        Name = Name.Trim(),
        BaseUri = Address,
        UserName = UserName,
        Enabled = Enabled,
        ScanOnStartup = ScanOnStartup
    };

    internal bool TryPrepareSave(out WebDavSource source, out string? password)
    {
        source = null!;
        password = null;
        try
        {
            if (!CanSubmit) return false;
            if (string.IsNullOrWhiteSpace(Name)) { Status = WebDavText.Error("NameRequired"); return false; }
            var address = WebDavTransport.NormalizeRoot(Address).AbsoluteUri;
            if (!IsWebDav)
            {
                if (string.IsNullOrWhiteSpace(UserName)) { Status = WebDavText.Error("AuthenticationRequired"); return false; }
                if (original is not null && (original.BaseUri != address || original.UserName != UserName))
                { Status = WebDavText.Error("InvalidAddress"); return false; }
                password = CatalogPassword;
                if (!_catalogTested && (original is null || password is not null))
                {
                    Status = ToolUtils.GetString("WebDavTestFirst");
                    return false;
                }
                source = CreateCatalogSource();
                source.BaseUri = address;
                return true;
            }
            // 每次修改地址、账号、密码或证书信任都会清除测试结果。保存时无需再次读取凭据库。
            if (_tested is not { } connection || connection.Root.AbsoluteUri != address)
            { Status = ToolUtils.GetString("WebDavTestFirst"); return false; }
            var roots = new List<string>();
            foreach (var folder in Folders) CollectSelectedRoots(folder, false, roots);
            if (roots.Count == 0) { Status = ToolUtils.GetString("WebDavChooseFolder"); return false; }
            if (roots.Contains(connection.Root.AbsolutePath)) { roots.Clear(); roots.Add(connection.Root.AbsolutePath); }
            source = new WebDavSource
            {
                Id = original?.Id ?? 0, Name = Name.Trim(), BaseUri = connection.Root.AbsoluteUri, UserName = connection.UserName,
                Roots = string.Join('\n', roots), ScanOnStartup = ScanOnStartup, ReadMetadata = ReadMetadata, Enabled = Enabled,
                TrustedCertificateOrigin = _trust?.Origin ?? "", TrustedCertificateSha256 = _trust?.Sha256 ?? ""
            };
            if (original is not null) source.CredentialKey = original.CredentialKey;
            password = original is not null && Password.Length == 0 && connection.UserName.Length != 0 ? null : connection.Password;
            return true;
        }
        catch (WebDavException ex) { Status = WebDavText.Error(ex.Code); return false; }
    }

    private bool HasSamePluginConfig(WebDavSource draft)
    {
        if (original is null || original.BaseUri != draft.BaseUri) return false;
        if (original.ProviderConfigJson == draft.ProviderConfigJson) return true;

        // 旧版只规范化 BaseUri 列，配置中可能仍是未补尾斜杠的输入。其他字段仍需逐项比较。
        var saved = SourceConfigJson.ParseStringMap(original.ProviderConfigJson);
        var current = SourceConfigJson.ParseStringMap(draft.ProviderConfigJson);
        if (saved.Count != current.Count) return false;
        var addressKey = GetPluginBaseUriField()?.Key;
        foreach (var pair in current)
        {
            if (!saved.TryGetValue(pair.Key, out var value)) return false;
            if (pair.Key != addressKey && pair.Value != value) return false;
        }
        return true;
    }

    internal bool TryPreparePluginSave(out WebDavSource source, out Dictionary<string, string>? secrets)
    {
        source = null!;
        secrets = null;
        try
        {
            if (!CanSubmit || _pluginDescriptor is null) return false;
            if (string.IsNullOrWhiteSpace(Name)) { Status = WebDavText.Error("NameRequired"); return false; }
            var (draft, draftSecrets) = BuildPluginDraft();

            if (IsOnDemand && _hasLinkedOnlineItems && original is not null &&
                OnlineAccountPolicy.Changed(original, draft, _pluginDescriptor))
            {
                Status = WebDavText.Error("OnlineAccountChanged");
                return false;
            }
            bool requireTest = original is null || IsPermissionReviewRequired || draftSecrets.Count > 0 ||
                !HasSamePluginConfig(draft);

            if (SupportsFolderTree)
            {
                if (!_pluginTested)
                {
                    if (requireTest || _savedRoots.Count == 0)
                    {
                        Status = ToolUtils.GetString("WebDavTestFirst");
                        return false;
                    }
                    draft.Roots = original!.Roots;
                }
                else
                {
                    var roots = new List<string>();
                    foreach (var folder in Folders) CollectSelectedRoots(folder, false, roots);
                    if (roots.Count == 0) { Status = ToolUtils.GetString("WebDavChooseFolder"); return false; }
                    if (roots.Contains("/")) { roots.Clear(); roots.Add("/"); }
                    draft.Roots = string.Join('\n', roots);
                }
            }
            else if (!_pluginTested && requireTest)
            {
                Status = ToolUtils.GetString("WebDavTestFirst");
                return false;
            }

            if (ShowAccountConfirmation && original is not null)
            {
                if (!ConfirmSameAccount)
                {
                    Status = WebDavText.Error("OnlineAccountUnconfirmed");
                    return false;
                }
                draft.ConfirmedOnlineAccountRevision = original.ConfigurationRevision;
            }
            source = draft;
            secrets = draftSecrets.Count == 0 && original is not null ? null : draftSecrets;
            return true;
        }
        catch (WebDavException ex) { Status = WebDavText.Error(ex.Code); return false; }
    }

    internal void ShowSaveUnavailable(string name) => Status = string.Format(ToolUtils.GetString("MusicSourcesSaveFailed"), name);

    private static void CollectSelectedRoots(WebDavTreeItem folder, bool selectedAncestor, List<string> roots)
    {
        if (folder.IsScanRoot && !selectedAncestor) roots.Add(folder.Href);
        foreach (var child in folder.Children) CollectSelectedRoots(child, selectedAncestor || folder.IsScanRoot, roots);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        _treeCancel.Cancel();
        Password = "";
        _draftGrant = null;
        AccountQr = "";
        foreach (var field in PluginFields) field.ClearSecret();
        _tested = null;
        _browseFolders = null;
        _ = DrainAsync();
    }
    private async Task DrainAsync()
    {
        try
        {
            if (SigningIn && SignInCommand.ExecutionTask is { } signIn) await signIn;
            if (ConnectCommand.ExecutionTask is { } task) await task;
            await Task.WhenAll([.. _treeLoads]);
        }
        catch (OperationCanceledException) { }
        finally { _treeCancel.Dispose(); _stop.Dispose(); }
    }
}
