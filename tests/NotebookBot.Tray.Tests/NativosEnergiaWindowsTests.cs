using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NotebookBot.Core.Energia;
using NotebookBot.Service.Energia;
using NotebookBot.Service.Telemetria;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class NativosEnergiaWindowsTests
{
    private static readonly string[] MetodosCompartilhados =
    [
        "GetSystemPowerStatus",
        "CloseHandle",
        "LocalFree",
        "PowerGetActiveScheme",
        "PowerSetActiveScheme",
        "PowerReadACValueIndex",
        "PowerReadDCValueIndex",
        "PowerWriteACValueIndex",
        "PowerWriteDCValueIndex",
        "OpenProcessToken"
    ];

    [Fact]
    public void NativosEnergiaWindows_EhInternoEstaticoEContemTodasAsDeclaracoesComSystem32()
    {
        var tipo = typeof(NativosEnergiaWindows);

        Assert.False(tipo.IsPublic);
        Assert.True(tipo.IsAbstract && tipo.IsSealed);

        var metodosPInvoke = tipo
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<LibraryImportAttribute>() is not null)
            .ToArray();

        Assert.Equal(MetodosCompartilhados.Length, metodosPInvoke.Length);

        foreach (var nome in MetodosCompartilhados)
        {
            var metodo = Assert.Single(metodosPInvoke, m => m.Name == nome);
            var attrBusca = metodo.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
            Assert.NotNull(attrBusca);
            Assert.Equal(DllImportSearchPath.System32, attrBusca.Paths);
        }

        var openProcessToken = Assert.Single(metodosPInvoke, m => m.Name == "OpenProcessToken");
        var parametros = openProcessToken.GetParameters();
        Assert.Equal(3, parametros.Length);
        Assert.Equal(typeof(SafeProcessHandle), parametros[0].ParameterType);
        Assert.Equal(typeof(uint), parametros[1].ParameterType);
        Assert.Equal(typeof(SafeAccessTokenHandle).MakeByRefType(), parametros[2].ParameterType);
        Assert.True(parametros[2].IsOut);

        var structStatus = tipo.GetNestedType("SystemPowerStatus", BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(structStatus);
        Assert.True(structStatus.IsValueType);
        Assert.False(structStatus.IsNestedPublic);
    }

    [Fact]
    public void ServiceETray_NaoDuplicamDeclaracoesCompartilhadasNemSystemPowerStatus()
    {
        Type[] tiposAuditados =
        [
            typeof(AdaptadorEnergiaWindows),
            typeof(ColetorBateriaWindows),
            typeof(ExecutorSessaoWindows),
            typeof(ExecutorProcessosAutorizadosInstancia)
        ];

        var todosTiposAuditados = tiposAuditados
            .SelectMany(t => new[] { t }.Concat(t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)))
            .Concat(typeof(ExecutorProcessosAutorizadosInstancia).Assembly
                .GetTypes()
                .Where(t => t.Name == "ProcessoSistemaReal"))
            .Distinct()
            .ToArray();

        foreach (var tipo in todosTiposAuditados)
        {
            var metodosPInvoke = tipo
                .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<LibraryImportAttribute>() is not null
                    || m.GetCustomAttribute<DllImportAttribute>() is not null)
                .Select(m => m.Name)
                .ToArray();

            foreach (var compartilhado in MetodosCompartilhados)
            {
                Assert.DoesNotContain(compartilhado, metodosPInvoke);
            }

            Assert.Null(tipo.GetNestedType("SYSTEM_POWER_STATUS", BindingFlags.Public | BindingFlags.NonPublic));
            Assert.Null(tipo.GetNestedType("SystemPowerStatus", BindingFlags.Public | BindingFlags.NonPublic));
        }
    }
}
