using Arkimentum.AppMonitor.Install;
using Arkimentum.AppMonitor.Models;
using Arkimentum.AppMonitor.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// <c>winget list --details</c> on a Windows in another language: winget translates the labels, not the values, and the
/// agent only knew the English labels, so there every MSIX copy looked like something else. The labels below are winget's own
/// (winget-cli v1.30.320, Localization/Resources/&lt;language&gt;/winget.resw); the output around them is constructed after
/// the English output of the same version, not captured on such a device.
/// </summary>
public class LocalizedWingetDetailsTests
{
    private sealed record Labels(string Found, string Version, string Publisher, string Identifier, string Family, string ProductCode,
        string Category, string Architecture, string Location, string Origin, string Upgrades,
        string Installer, string InstallerType, string InstallerUrl, string NoInstaller);

    private static readonly Dictionary<string, Labels> Languages = new()
    {
        ["de-DE"] = new(Found: "Gefunden", Version: "Version:", Publisher: "Herausgeber:", Identifier: "Lokaler Bezeichner:", Family: "Paketfamilienname:", ProductCode: "Produktcode:",
            Category: "Installer-Kategorie:", Architecture: "Installierte Architektur:", Location: "Installationsspeicherort:", Origin: "Ursprungsquelle:", Upgrades: "Verfügbare Upgrades:",
            Installer: "Installationsprogramm:", InstallerType: "Installertyp:", InstallerUrl: "Installer-URL:", NoInstaller: "Es wurde kein anwendbarer Installer gefunden. Weitere Informationen finden Sie in den Protokollen."),
        ["es-ES"] = new(Found: "Encontrado", Version: "Versión:", Publisher: "Editor:", Identifier: "Identificador local:", Family: "Nombre de familia de paquete:", ProductCode: "Código de producto:",
            Category: "Categoría del instalador:", Architecture: "Arquitectura instalada:", Location: "Ubicación instalada:", Origin: "Fuente de origen:", Upgrades: "Actualizaciones disponibles:",
            Installer: "Instalador:", InstallerType: "Tipo de instalador:", InstallerUrl: "Dirección URL del instalador:", NoInstaller: "No se ha encontrado ningún instalador aplicable; consulte los registros para obtener más detalles."),
        ["fr-FR"] = new(Found: "Trouvé", Version: "Version\u00a0:", Publisher: "Publisher\u00a0:", Identifier: "Identifiant local\u00a0:", Family: "Nom de la famille de packages\u00a0:", ProductCode: "Code du produit\u00a0:",
            Category: "Catégorie du programme d’installation\u00a0:", Architecture: "Architecture installée\u00a0:", Location: "Emplacement de l’installation\u00a0:", Origin: "Source d’origine\u00a0:", Upgrades: "Mises à niveau disponibles\u00a0:",
            Installer: "Programme d'installation\u00a0:", InstallerType: "Type du programme d’installation\u00a0:", InstallerUrl: "URL du programme d’installation\u00a0:", NoInstaller: "Aucun programme d’installation applicable n’a été trouvé. Pour plus d’informations, consultez les journaux."),
        ["it-IT"] = new(Found: "Trovato", Version: "Versione:", Publisher: "Editore:", Identifier: "Identificatore locale:", Family: "Nome della famiglia di pacchetti:", ProductCode: "Codice prodotto:",
            Category: "Categoria programma di installazione:", Architecture: "Architettura installata:", Location: "Posizione installata:", Origin: "Origine:", Upgrades: "Aggiornamenti disponibili:",
            Installer: "Programma di installazione:", InstallerType: "Tipo di programma di installazione:", InstallerUrl: "URL del programma di installazione:", NoInstaller: "Nessun programma di installazione applicabile trovato. Per ulteriori dettagli, vedere i log."),
        ["ja-JP"] = new(Found: "見つかりました", Version: "バージョン:", Publisher: "公開元:", Identifier: "ローカル識別子:", Family: "パッケージ ファミリ名:", ProductCode: "製品コード:",
            Category: "インストーラー カテゴリ:", Architecture: "インストールされたアーキテクチャ:", Location: "インストール場所:", Origin: "ソース提供元:", Upgrades: "利用可能なアップグレード:",
            Installer: "インストーラー:", InstallerType: "インストーラーの種類:", InstallerUrl: "インストーラーの URL:", NoInstaller: "該当するインストーラーが見つかりません。詳細については、ログを参照してください。"),
        ["ko-KR"] = new(Found: "찾음", Version: "버전:", Publisher: "게시자:", Identifier: "로컬 식별자", Family: "패키지 패밀리 이름:", ProductCode: "제품 코드:",
            Category: "설치 관리자 범주:", Architecture: "설치된 아키텍처:", Location: "설치된 위치:", Origin: "원본 소스:", Upgrades: "사용 가능한 업그레이드:",
            Installer: "설치 관리자:", InstallerType: "설치 관리자 유형:", InstallerUrl: "설치 관리자 URL:", NoInstaller: "적용 가능한 설치 관리자를 찾을 수 없습니다. 자세한 내용은 로그를 참조하십시오."),
        ["pt-BR"] = new(Found: "Encontrado", Version: "Versão:", Publisher: "Fornecedor:", Identifier: "Identificador Local:", Family: "Nome da Família de Pacotes:", ProductCode: "Código do Produto:",
            Category: "Categoria do Instalador:", Architecture: "Arquitetura Instalada:", Location: "Local de Instalação:", Origin: "Fonte de Origem:", Upgrades: "Atualizações Disponíveis:",
            Installer: "Instaladora:", InstallerType: "Tipo de instalador:", InstallerUrl: "URL do instalador:", NoInstaller: "Nenhum instalador aplicável encontrado; consulte os logs para obter mais detalhes."),
        ["ru-RU"] = new(Found: "Найдено", Version: "Версия:", Publisher: "Издатель:", Identifier: "Локальный идентификатор:", Family: "Имя семейства пакетов", ProductCode: "Код продукта:",
            Category: "Категория установщика:", Architecture: "Установленная архитектура:", Location: "Установленное расположение:", Origin: "Источник пакета:", Upgrades: "Доступные обновления:",
            Installer: "Установщик:", InstallerType: "Тип установщика:", InstallerUrl: "URL-адрес установщика:", NoInstaller: "Применимый установщик не найден. Дополнительные сведения см. в журналах."),
        ["zh-CN"] = new(Found: "已找到", Version: "版本:", Publisher: "发布者:", Identifier: "本地标识符:", Family: "包系列名称:", ProductCode: "产品代码:",
            Category: "安装程序类别:", Architecture: "已安装的体系结构:", Location: "安装位置:", Origin: "源位置:", Upgrades: "可用升级:",
            Installer: "安装：", InstallerType: "安装程序类型：", InstallerUrl: "安装程序 URL：", NoInstaller: "找不到适用的安装程序;有关详细信息，请参阅日志。"),
        ["zh-TW"] = new(Found: "找到", Version: "版本:", Publisher: "發行者:", Identifier: "本機識別碼:", Family: "套件系列名稱:", ProductCode: "產品碼:",
            Category: "安裝程式類別:", Architecture: "安裝結構:", Location: "安裝位置:", Origin: "原始來源:", Upgrades: "可用的升級:",
            Installer: "安裝程式:", InstallerType: "安裝程式類型:", InstallerUrl: "安裝程式 URL:", NoInstaller: "找不到適用的安裝程式;請參閱紀錄檔以取得詳細資料。"),
    };

    public static TheoryData<string> AllLanguages => new(Languages.Keys);

    private const string Exe = "Mozilla.Firefox";
    private const string Msix = "Mozilla.Firefox.MSIX";
    private const string MsixIdentifier = @"MSIX\Mozilla.MozillaFirefox_157.0.0.0_x64__jag0gd4e3s9p2";
    private const string Family = "mozilla.mozillafirefox_jag0gd4e3s9p2";
    private const string ArpIdentifier = @"ARP\User\X64\Mozilla Firefox 156.0.1 (x64 en-US)";

    /// <summary>The two Firefox rows of CPC-hsk-HSNE00X (see <see cref="MsixCopyUpdateTests"/>) under another language's labels.</summary>
    private static string TwoRows(Labels l) =>
        $"(1/2) Mozilla Firefox [{Exe}]\r\n" +
        $"{l.Version} 157.0.0.0\r\n" +
        $"{l.Identifier} {MsixIdentifier}\r\n" +
        $"{l.Family} {Family}\r\n" +
        $"{l.Category} msix\r\n" +
        $"{l.Architecture} X64\r\n" +
        $"{l.Location} C:\\Program Files\\WindowsApps\\Mozilla.MozillaFirefox_157.0.0.0_x64__jag0gd4e3s9p2\r\n" +
        $"{l.Origin} winget\r\n" +
        $"{l.Upgrades}\r\n" +
        "  winget [157.0.1]\r\n" +
        $"(2/2) Mozilla Firefox (x64 en-US) [{Exe}]\r\n" +
        $"{l.Version} 156.0.1\r\n" +
        $"{l.Publisher} Mozilla\r\n" +
        $"{l.Identifier} {ArpIdentifier}\r\n" +
        $"{l.ProductCode} mozilla firefox 156.0.1 (x64 en-us)\r\n" +
        $"{l.Category} exe\r\n" +
        $"{l.Architecture} X64\r\n" +
        $"{l.Location} C:\\Program Files\\Mozilla Firefox\r\n" +
        $"{l.Origin} winget\r\n" +
        $"{l.Upgrades}\r\n" +
        "  winget [157.0.1]\r\n";

    [Theory]
    [MemberData(nameof(AllLanguages))]
    public void The_details_are_read_by_value_in_every_language_winget_speaks(string language)
    {
        var rows = WingetOutputParser.ParseListDetails(TwoRows(Languages[language]));

        Assert.Equal(2, rows.Count);
        Assert.Equal(("Mozilla Firefox", Exe, "157.0.0.0", MsixIdentifier, Family, "msix"),
            (rows[0].Name, rows[0].Id, rows[0].Version, rows[0].LocalIdentifier, rows[0].PackageFamilyName, rows[0].InstallerCategory));
        Assert.Equal(("Mozilla Firefox (x64 en-US)", Exe, "156.0.1", ArpIdentifier, null, "exe"),
            (rows[1].Name, rows[1].Id, rows[1].Version, rows[1].LocalIdentifier, rows[1].PackageFamilyName, rows[1].InstallerCategory));
    }

    [Fact]
    public void A_value_that_cannot_be_told_for_certain_stays_unknown()
    {
        var l = Languages["de-DE"];

        // winget leaves out a version it does not have; the publisher that moves up is no version, whatever it begins with.
        foreach (var publisher in new[] { "1Password", "7-Zip", "360 Total Security", "msix" })
        {
            var row = Assert.Single(WingetOutputParser.ParseListDetails($"App [Contoso.App]\r\n{l.Publisher} {publisher}\r\n{l.Origin} winget\r\n"));
            Assert.Equal((null, null, null, null), (row.Version, row.LocalIdentifier, row.PackageFamilyName, row.InstallerCategory));
        }

        // The category has to agree with the identifier, the family with the package.
        var contradiction = Assert.Single(WingetOutputParser.ParseListDetails(
            $"App [Contoso.App]\r\n{l.Version} 1.0\r\n{l.Identifier} {MsixIdentifier}\r\n{l.Family} contoso.other_8wekyb3d8bbwe\r\n{l.Category} exe\r\n"));
        Assert.Equal(("1.0", null, null), (contradiction.Version, contradiction.PackageFamilyName, contradiction.InstallerCategory));

        // Two values that may both be the category: a product code can be any word.
        var ambiguous = Assert.Single(WingetOutputParser.ParseListDetails(
            $"App [Contoso.App]\r\n{l.Version} 1.0\r\n{l.Identifier} ARP\\Machine\\X64\\portable\r\n{l.ProductCode} portable\r\n{l.Category} exe\r\n"));
        Assert.Null(ambiguous.InstallerCategory);
    }

    [Fact]
    public void A_line_that_ends_in_brackets_is_no_further_record()
    {
        var l = Languages["ja-JP"];

        var row = Assert.Single(WingetOutputParser.ParseListDetails(
            $"App [Contoso.App]\r\n{l.Version} 1.0\r\n{l.Publisher} Contoso [EMEA]\r\n{l.Upgrades}\r\n  winget [2.0]\r\n  msstore [2.0]\r\n"));
        Assert.Equal(("Contoso.App", "1.0"), (row.Id, row.Version));

        var two = WingetOutputParser.ParseListDetails(
            $"(1/2) App [Contoso.App]\r\n{l.Publisher} Contoso [EMEA]\r\n{l.Version} x\r\n(2/2) App [Contoso.App]\r\n{l.Version} 2.0\r\n");
        Assert.Equal([null, "2.0"], two.Select(r => r.Version));
    }

    [Theory]
    [MemberData(nameof(AllLanguages))]
    public void An_msix_copy_is_handed_to_the_service_in_every_language(string language)
    {
        const string id = "Microsoft.WindowsAppRuntime.1.6";
        var l = Languages[language];
        var output = string.Concat(new[] { "x86", "x64" }.Select((arch, i) =>
            $"({i + 1}/2) WindowsAppRuntime.1.6 [{id}]\r\n{l.Version} 1.6.6\r\n" +
            $"{l.Identifier} MSIX\\{id}_6000.519.297.0_{arch}__8wekyb3d8bbwe\r\n" +
            $"{l.Family} microsoft.windowsappruntime.1.6_8wekyb3d8bbwe\r\n{l.Category} msix\r\n{l.Architecture} {arch}\r\n"));

        var (handOver, family, reason) = WingetProvider.EvaluateHandOver(WingetOutputParser.ParseListDetails(output), id);

        Assert.True(handOver, reason);
        Assert.Equal("microsoft.windowsappruntime.1.6_8wekyb3d8bbwe", family);
    }

    // ---------------------------------------------------------------- the scan's question about an MSIX copy

    private static string Table(params string[][] rows)
    {
        string Line(string[] c) => $"{c[0],-30}{c[1],-24}{c[2],-14}{c[3],-14}{c[4]}".TrimEnd();
        return Line(["Name", "Id", "Version", "Available", "Source"]) + "\r\n" + new string('-', 90) + "\r\n" + string.Concat(rows.Select(r => Line(r) + "\r\n"));
    }

    /// <summary>
    /// The scan of <see cref="MsixCopyUpdateTests"/> with the localized answers of <c>list --details</c> and
    /// <c>show --installer-type msix</c>: winget exits with 0 also when no installer matches, and only says so.
    /// </summary>
    private static async Task<UpdateCheckResult> Scan(Labels l, string msixVersion)
    {
        var both = Table(["Mozilla Firefox", Exe, "157.0.0.0", "157.0.1", "winget"], ["Mozilla Firefox (x64 en-US)", Exe, "156.0.1", "157.0.1", "winget"]);
        string Show(string id, string version, string installer) =>
            $"{l.Found} Mozilla Firefox [{id}]\r\n{l.Version} {version}\r\n{l.Publisher} Mozilla\r\n{l.Installer}\r\n{installer}";
        Task<ProcessRunResult> Run(string args, TimeSpan timeout, ExecutionContextInfo context, CancellationToken ct)
        {
            var output = args.Contains("--details") ? TwoRows(l)
                : args.StartsWith($"show --id {Msix} ", StringComparison.Ordinal) ? Show(Msix, msixVersion, $"  {l.InstallerType} msix\r\n  {l.InstallerUrl} https://example.invalid/firefox.msix\r\n")
                : args.StartsWith("show ", StringComparison.Ordinal) ? Show(Exe, "157.0.1", $"  {l.NoInstaller}\r\n")
                : both;
            return Task.FromResult(new ProcessRunResult(0, output, string.Empty));
        }

        var user = new ExecutionContextInfo { IsSystem = false, UserSid = "S-1-5-21-1-2-3-1001", SessionId = 1 };
        var firefox = new AppPolicy
        {
            AppId = "firefox", DisplayName = "Mozilla Firefox", WingetId = $"{Exe};{Msix}", DetectDisplayNameRegex = "^Mozilla Firefox", Context = InstallContext.Auto,
        };
        var provider = new WingetProvider(NullLogger<WingetProvider>.Instance, new ProviderOptions()) { LookupRunner = Run };
        await provider.PrepareScanAsync([firefox], user, CancellationToken.None);
        return await provider.CheckAsync(firefox, null, user, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(AllLanguages))]
    public async Task An_msix_copy_is_not_offered_an_exe_and_gets_its_own_packages_update_in_every_language(string language)
    {
        var upToDate = await Scan(Languages[language], "157.0");
        Assert.True(upToDate.IsInstalled);
        Assert.False(upToDate.UpdateAvailable, $"offered {upToDate.AvailableVersion} under {upToDate.WingetId}");

        var outdated = await Scan(Languages[language], "157.0.1.0");
        Assert.True(outdated.UpdateAvailable);
        Assert.Equal((Msix, "157.0.1.0"), (outdated.WingetId, outdated.AvailableVersion));
    }
}
