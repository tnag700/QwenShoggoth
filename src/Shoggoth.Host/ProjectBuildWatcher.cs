using Shoggoth.Core.Projects;

namespace Shoggoth.Host;

/// <summary>Проверяет активный проект при открытии и после изменения исходников.</summary>
public sealed class ProjectBuildWatcher(ProjectRegistry projects, ILogger<ProjectBuildWatcher> log, IConfiguration config) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            var owner = projects.Active;
            if (owner?.Kanban.Builds is not { } builds) continue;
            try
            {
                var proof = await builds.CheckAsync(stoppingToken);
                if (proof.RuntimePassed is false && !proof.Success)
                    projects.WithActiveProject(owner, () => owner.Supervisor.ReconcileDelivery(proof,
                        wake: !config.GetValue("Shoggoth:Win64Build:VerifyOnly", false)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                log.LogWarning("Проверка результата не завершена ({Reason}). Повтор при следующем опросе.", ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
