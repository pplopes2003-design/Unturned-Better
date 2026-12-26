using UnityEngine;

namespace SDG.Unturned
{
    /// <summary>
    /// Ajustes globais de desempenho (2026-12-26), aplicados uma vez quando o
    /// jogo abre, antes de qualquer cena.
    ///
    /// Stack trace de aviso: cada Debug.LogWarning (nosso ou do proprio Unity,
    /// como "The referenced script ... is missing" ao carregar o mapa) faz o
    /// Unity percorrer a pilha de chamadas e escrever umas 10 linhas extras no
    /// log. No carregamento do mapa isso acontece centenas de vezes. Erros e
    /// excecoes continuam com a pilha completa, para depuracao.
    /// </summary>
    internal static class GamePerformanceTweaks
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Apply()
        {
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
        }
    }
}
