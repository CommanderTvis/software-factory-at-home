/// <summary>
/// Решение, в котором собраны неудобные места MSBuild: общие props с условиями, центральные версии пакетов, ресурсы с переводами, копируемые
/// файлы, Razor, несколько target framework, свои цели с входами и без, программа из цели, задача внутри процесса, чтение файла при вычислении.
/// </summary>
internal static class Zoo
{
    public const string Solution = "Zoo.slnx";

    public static readonly Dictionary<string, string> Files = new()
    {
        [".gitignore"] = "bin/\nobj/\n",
        ["global.json"] = "",
        ["Zoo.slnx"] = """
            <Solution>
              <Project Path="Core/Core.csproj" />
              <Project Path="Data/Data.csproj" />
              <Project Path="Old/Old.csproj" />
              <Project Path="Web/Web.csproj" />
              <Project Path="App/App.csproj" />
              <Project Path="Tests/Tests.csproj" />
              <Project Path="Plugin/Plugin.csproj" />
              <Project Path="Speed/Speed.csproj" />
            </Solution>
            """,
        ["Directory.Build.props"] = """
            <Project>
              <Import Project="build/Version.props" Condition="Exists('$(MSBuildThisFileDirectory)build/Version.props')" />
              <PropertyGroup>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <Feature Condition="'$(Feature)' == ''">plain</Feature>
                <DefineConstants Condition="'$(Feature)' == 'loud'">$(DefineConstants);LOUD</DefineConstants>
                <Motto>$([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory)build/motto.txt').Trim())</Motto>
              </PropertyGroup>
            </Project>
            """,
        ["Directory.Packages.props"] = """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageVersion Include="MimeTypes" Version="2.5.2" />
                <PackageVersion Include="BenchmarkDotNet.Annotations" Version="0.16.0-preview.2" />
                <PackageVersion Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageVersion Include="xunit" Version="2.9.3" />
                <PackageVersion Include="xunit.runner.visualstudio" Version="3.1.4" />
              </ItemGroup>
            </Project>
            """,
        ["build/Version.props"] = "<Project><PropertyGroup><Version>1.2.3</Version></PropertyGroup></Project>\n",
        ["build/motto.txt"] = "calm\n",
        ["Core/Core.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>$(ZooFramework)</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <NoWarn>$(NoWarn);CS1591</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <InternalsVisibleTo Include="Tests" />
                <Template Include="Templates/*.txt" />
              </ItemGroup>
              <!-- Своя цель со входами и выходами: пишет исходник из шаблонов. -->
              <Target Name="FromTemplates" BeforeTargets="CoreCompile" Inputs="@(Template)" Outputs="$(IntermediateOutputPath)%(Template.Filename).g.cs">
                <PropertyGroup><_Text>$([System.IO.File]::ReadAllText('%(Template.FullPath)').Trim())</_Text></PropertyGroup>
                <WriteLinesToFile File="$(IntermediateOutputPath)%(Template.Filename).g.cs" Lines="namespace Core%3B internal static class T%(Template.Filename) { public const string Text = &quot;$(_Text)&quot;%3B }" Overwrite="true" />
              </Target>
              <Target Name="AddTemplates" AfterTargets="FromTemplates" BeforeTargets="CoreCompile">
                <ItemGroup><Compile Include="@(Template->'$(IntermediateOutputPath)%(Filename).g.cs')" /></ItemGroup>
              </Target>
            </Project>
            """,
        ["Core/Templates/Greeting.txt"] = "hello\n",
        ["Core/Entity.cs"] = "namespace Core;\n\n/// <summary>Entity.</summary>\npublic class Entity\n{\n    public int Id { get; set; }\n\n    public string Describe()\n    {\n        return \"entity \" + Id;\n    }\n}\n",
        ["Core/Words.cs"] = "namespace Core;\n\npublic static class Words\n{\n    public static string Hello => new System.Resources.ResourceManager(\"Core.Strings\", typeof(Words).Assembly).GetString(\"Hello\") ?? \"\";\n    public static string Template => TGreeting.Text;\n#if LOUD\n    public static bool IsLoud => true;\n#else\n    public static bool IsLoud => false;\n#endif\n}\n",
        // Имя такого типа содержит хеш пути, поэтому ссылочная сборка у каждого worktree своя.
        ["Core/Local.cs"] = "namespace Core;\n\nfile sealed class Hidden\n{\n    public int Value = 3;\n}\n\npublic static class Local\n{\n    public static int Get()\n    {\n        return new Hidden().Value;\n    }\n}\n",
        ["Core/Strings.resx"] = Resx("Hello", "Hello"),
        ["Core/Strings.de.resx"] = Resx("Hello", "Hallo"),
        ["Data/Data.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>$(ZooFramework);netstandard2.0</TargetFrameworks><LangVersion>latest</LangVersion></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Core/Core.csproj" Condition="'$(TargetFramework)' != 'netstandard2.0'" />
                <Compile Remove="Store.cs" Condition="'$(TargetFramework)' == 'netstandard2.0'" />
                <ProjectReference Include="../Old/Old.csproj" />
                <PackageReference Include="Newtonsoft.Json" />
                <!-- Исходник из пакета: SDK кладёт его в папку, названную хешем, в который входит и путь проекта. -->
                <PackageReference Include="MimeTypes" PrivateAssets="all" />
                <None Update="seed.json" CopyToOutputDirectory="PreserveNewest" />
                <Content Include="files/**" CopyToOutputDirectory="Always" />
                <EmbeddedResource Include="schema.sql" />
              </ItemGroup>
            </Project>
            """,
        // У netstandard2.0 нет ссылочной сборки: зависимые компилируются с тем, что лежит в bin.
        ["Old/Old.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><LangVersion>latest</LangVersion><ImplicitUsings>disable</ImplicitUsings></PropertyGroup>
            </Project>
            """,
        ["Old/Base.cs"] = "namespace Old;\n\npublic class Base\n{\n    public const int Size = 1;\n\n    public string Name()\n    {\n        return \"base\";\n    }\n}\n",
        ["Data/Sized.cs"] = "namespace Data;\n\npublic class Sized : Old.Base\n{\n    public int Twice => Size * 2;\n}\n",
        ["Data/Store.cs"] = "using Core;\n\nnamespace Data;\n\npublic class Store\n{\n    public Entity Load(int id)\n    {\n        return new Entity { Id = id };\n    }\n}\n",
        ["Data/Json.cs"] = "namespace Data;\n\npublic static class Json\n{\n    public static string Write(object value)\n    {\n        return Newtonsoft.Json.JsonConvert.SerializeObject(value);\n    }\n}\n",
        ["Data/seed.json"] = "{ \"items\": [1, 2, 3] }\n",
        ["Data/files/a.txt"] = "a\n",
        ["Data/files/deep/b.txt"] = "b\n",
        ["Data/schema.sql"] = "create table t (id int);\n",
        ["Web/Web.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>$(ZooFramework)</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Data/Data.csproj" /></ItemGroup>
            </Project>
            """,
        ["Web/Program.cs"] = "var builder = WebApplication.CreateBuilder(args);\nbuilder.Services.AddRazorPages();\nvar app = builder.Build();\napp.MapStaticAssets();\napp.MapRazorPages();\napp.MapGet(\"/store\", () => new Data.Store().Load(1).Describe());\napp.Run();\n",
        ["Web/Pages/Index.cshtml"] = "@page\n<h1>Index</h1>\n<p>@Core.Words.Hello</p>\n",
        ["Web/Pages/Index.cshtml.css"] = "h1 { color: red; }\n",
        ["Web/Pages/_ViewImports.cshtml"] = "@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n",
        ["Web/wwwroot/site.js"] = "console.log('site');\n",
        ["Web/wwwroot/site.css"] = "body { margin: 0; }\n",
        ["Web/appsettings.json"] = "{ \"Mode\": \"plain\" }\n",
        ["App/App.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>$(ZooFramework)</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Data/Data.csproj" />
                <AssemblyMetadata Include="Motto" Value="$(Motto)" />
              </ItemGroup>
              <!-- Программа из цели, о входах которой проект молчит. -->
              <Target Name="Stamp" AfterTargets="Build">
                <Exec Command="cat ../build/motto.txt ../Data/seed.json > $(OutDir)stamp.txt" />
              </Target>
              <!-- Хеш файла, в котором записан путь: в другом worktree он другой, хотя самого пути рядом с ним нет. -->
              <Target Name="Seal" AfterTargets="Build">
                <WriteLinesToFile File="$(IntermediateOutputPath)place.txt" Lines="$(MSBuildProjectDirectory)" Overwrite="true" WriteOnlyWhenDifferent="true" />
                <GetFileHash Files="$(IntermediateOutputPath)place.txt"><Output TaskParameter="Hash" PropertyName="_Seal" /></GetFileHash>
                <WriteLinesToFile File="$(OutDir)place.seal" Lines="$(_Seal)" Overwrite="true" WriteOnlyWhenDifferent="true" />
              </Target>
            </Project>
            """,
        ["App/Program.cs"] = "Console.WriteLine(new Data.Store().Load(7).Describe());\nConsole.WriteLine(Core.Words.Hello + Core.Words.Template + Core.Words.IsLoud);\n",
        ["Plugin/Plugin.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>$(ZooFramework)</TargetFramework>
                <!-- Результат ложится внутрь другого проекта, как у nopCommerce. -->
                <OutputPath>../App/plugins/$(Configuration)</OutputPath>
                <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="../Core/Core.csproj" Private="false" /></ItemGroup>
              <UsingTask TaskName="Count" TaskFactory="RoslynCodeTaskFactory" AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
                <ParameterGroup><Folder ParameterType="System.String" Required="true" /><Into ParameterType="System.String" Required="true" /></ParameterGroup>
                <Task><Code Type="Fragment" Language="cs"><![CDATA[
                  long length = 0;
                  foreach (var file in System.IO.Directory.GetFiles(Folder, "*.cs")) length += System.IO.File.ReadAllText(file).Length;
                  System.IO.File.WriteAllText(Into, length.ToString());
                ]]></Code></Task>
              </UsingTask>
              <Target Name="CountSources" AfterTargets="Build"><Count Folder="$(MSBuildProjectDirectory)" Into="$(OutDir)count.txt" /></Target>
            </Project>
            """,
        ["Plugin/Extension.cs"] = "namespace Plugin;\n\npublic class Extension\n{\n    public string Name()\n    {\n        return \"extension\" + new Core.Entity().Id;\n    }\n}\n",
        // Задача из пакета переписывает сборку после компиляции.
        ["Speed/Speed.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>$(ZooFramework)</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="BenchmarkDotNet.Annotations" />
                <ProjectReference Include="../Data/Data.csproj" />
              </ItemGroup>
            </Project>
            """,
        ["Speed/Loading.cs"] = "namespace Speed;\n\npublic class Loading\n{\n    [BenchmarkDotNet.Attributes.Benchmark]\n    public string Load()\n    {\n        return \"loaded \" + new Data.Store().Load(1).Describe();\n    }\n}\n",
        ["Tests/Tests.csproj"] = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>$(ZooFramework)</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" />
                <PackageReference Include="xunit" />
                <PackageReference Include="xunit.runner.visualstudio" />
                <ProjectReference Include="../Data/Data.csproj" />
                <Using Include="Xunit" />
              </ItemGroup>
            </Project>
            """,
        ["Tests/StoreTests.cs"] = "public class StoreTests\n{\n    [Fact]\n    public void Loads()\n    {\n        Assert.Equal(\"entity 3\", new Data.Store().Load(3).Describe());\n    }\n}\n",
    };

    public static string Resx(string name, string value) =>
        "<root>\n  <resheader name=\"resmimetype\"><value>text/microsoft-resx</value></resheader>\n  <resheader name=\"version\"><value>2.0</value></resheader>\n"
        + "  <resheader name=\"reader\"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>\n  <resheader name=\"writer\"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>\n"
        + $"  <data name=\"{name}\" xml:space=\"preserve\"><value>{value}</value></data>\n</root>\n";

    /// <param name="isHard">С чтением файлов, путь к которым известен только во время сборки, с программой из цели и с задачей внутри процесса. С ними движок чаще выполняет цели.</param>
    public static void Create(string directory, string sdk, bool isHard)
    {
        foreach (var (name, text) in Files)
        {
            var content = text;
            if (!isHard)
            {
                content = content.Replace("<PropertyGroup><_Text>$([System.IO.File]::ReadAllText('%(Template.FullPath)').Trim())</_Text></PropertyGroup>",
                    "<ReadLinesFromFile File=\"%(Template.FullPath)\"><Output TaskParameter=\"Lines\" PropertyName=\"_Text\" /></ReadLinesFromFile>");
                if (name == "App/App.csproj")
                    content = content[..content.IndexOf("  <!-- Программа из цели", StringComparison.Ordinal)] + "</Project>\n";
                if (name == "Plugin/Plugin.csproj")
                    content = content[..content.IndexOf("  <UsingTask", StringComparison.Ordinal)] + "</Project>\n";
            }
            var path = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name == "global.json"
                ? $"{{ \"sdk\": {{ \"version\": \"{sdk}\" }} }}\n"
                : content.Replace("$(ZooFramework)", $"net{sdk.Split('.')[0]}.0"));
        }
    }
}
