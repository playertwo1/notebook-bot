using NotebookBot.Core.Energia;

namespace NotebookBot.Service.Energia;

/// <summary>
/// Abstração para isolar chamadas reais de energia, tampa, planos e desligamento do Windows
/// (PowrProf, User32, Kernel32) permitindo injeção de fakes em testes automatizados (N4.4–N4.6).
/// </summary>
public interface IAdaptadorEnergiaWindows
{
    EstadoEnergiaSistema ConsultarEstadoEnergia();

    bool ConsultarDisponibilidadeHibernacao();

    ResultadoOperacaoEnergia DefinirAcaoTampa(TipoAlimentacao alimentacao, AcaoTampa acao);

    ResultadoOperacaoEnergia AplicarPlanoEnergia(PlanoEnergiaBase plano);

    ResultadoOperacaoEnergia Suspender();

    ResultadoOperacaoEnergia Hibernar();

    ResultadoOperacaoEnergia Reiniciar();

    ResultadoOperacaoEnergia Desligar();
}
