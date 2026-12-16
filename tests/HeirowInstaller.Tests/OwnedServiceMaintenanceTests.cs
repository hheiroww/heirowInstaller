using HeirowInstaller.Core;
using System.Text.Json;

internal sealed partial class AcceptanceSuite
{
    private async Task OwnedServiceMaintenance()
    {
        var dir = Area("owned-service");
        var exe = Path.Combine(dir, "Sample Service.exe");
        True(InstalledServiceMaintenance.MatchesImage($"\"{exe}\" --run", exe));
        True(!InstalledServiceMaintenance.MatchesImage($"{exe} --run", exe));
        True(!InstalledServiceMaintenance.MatchesImage($"\"{exe}\".other", exe));
        True(!InstalledServiceMaintenance.MatchesImage($"\"{exe}.other\"", exe));
        Equal(0, WindowsMsiServices.Discover("not-a-product", dir).Count);
        True(!InstalledServiceMaintenance.Applies(new() { Scope = "machine", IsMsi = true, Isolated = true,
            MsiProductCode = Guid.NewGuid().ToString(), PublisherKeySha256 = new string('a', 64) }));
        var profile = JsonSerializer.Deserialize<UpdateCompanionConfiguration>(
            """{"VerifiedMachineMsiProductCode":"not-authority"}""")!;
        True(profile.VerifiedMachineMsiProductCode is null);

        var stopped = new ServiceFixture { Active = false };
        var live = new ServiceFixture();
        await using (var lease = new InstalledServiceMaintenance())
        {
            await lease.StopOneAsync(stopped, default);
            await lease.StopOneAsync(live, default);
            True(!live.Active);
        }
        True(live.Active && live.Restarts == 1 && !stopped.Active && stopped.Restarts == 0);
        await using (var lease = new InstalledServiceMaintenance())
        {
            using var cancellation = new CancellationTokenSource();
            live.AfterStop = cancellation.Cancel;
            await Throws<OperationCanceledException>(() => lease.StopOneAsync(live, cancellation.Token));
        }
        True(live.Active && live.Restarts == 2);
        await using (var lease = new InstalledServiceMaintenance())
        {
            live.AfterStop = null;
            await lease.StopOneAsync(live, default);
            lease.Complete();
        }
        True(!live.Active && live.Restarts == 2); // A successful MSI owns the final state.
    }

    private sealed class ServiceFixture : InstalledServiceMaintenance.IService
    {
        public string Name => "unit-test";
        public bool Active = true;
        public int Restarts;
        public Action? AfterStop;
        public Task StopAsync(Action stoppedByUs, CancellationToken token)
        {
            if (Active)
            {
                Active = false;
                stoppedByUs();
                AfterStop?.Invoke();
                token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        }

        public Task RestoreAsync()
        {
            Active = true;
            Restarts++;
            return Task.CompletedTask;
        }
    }
}
