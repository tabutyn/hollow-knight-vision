using Avalonia.Threading;
using HollowKnightVision.Windows.Core;
using HollowKnightVision.Windows.Host;

namespace HollowKnightVision.Desktop;

public sealed partial class MainWindow
{
    private ProfileLaunch? pendingAtlasProfile;
    private bool profileAtlasChanging;
    private bool profileAtlasSwitchFailed;
    private bool closeAfterProfileAtlas;

    private bool ProfileAtlasHeld => profileAtlasChanging || pendingAtlasProfile.HasValue
        || profileAtlasSwitchFailed || profileLaunchDetector.AwaitingGameplay;

    private async void ActivatePendingAtlasProfile()
    {
        if (pendingAtlasProfile is not { } launch || profileAtlasChanging || atlasOperation is not null
            || gameplayOperation is not null || atlasStatesWindow is not null || playerOpsBusy
            || transferringLibrary || finishingGameplayRecording || replayChanging)
            return;
        pendingAtlasProfile = null;
        profileAtlasChanging = true;
        var succeeded = false;
        const string switching = "Opening the Atlases for this playthrough…";
        try
        {
            await RunAtlasOperationAsync(switching, atlasToken => RunGameplayOperationAsync(switching, async gameplayToken =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(atlasToken, gameplayToken);
                if (gameplayRecorder is not null) await SaveGameplayRecordingAsync();
                await SwitchAtlasProfileAsync(launch, cancellation.Token);
                succeeded = true;
            }, profileSwitch: true), profileSwitch: true);
        }
        finally
        {
            profileAtlasSwitchFailed = !succeeded;
            profileAtlasChanging = false;
            UpdateAtlasUi();
            UpdateGameplayAtlasUi();
            if (closeAfterProfileAtlas) Dispatcher.UIThread.Post(Close);
        }
    }

    private async Task SwitchAtlasProfileAsync(ProfileLaunch launch, CancellationToken token)
    {
        var world = gameplayMap?.WorldDirectory ?? SelectedGameplayWorld();
        var currentGameplay = gameplayMap;
        var currentHacker = atlasInitialized ? atlasCapture : null;
        var currentHackerProfile = atlasProfile;
        var offsets = new Dictionary<string, AtlasPoint>(atlasOffsets);
        var resumeGameplay = gameplayMapping;
        var resumeHacker = atlasLive;
        var result = await Task.Run(() =>
        {
            var states = GameplayStates;
            var currentOwner = SaveProfileAtlas.Read(world);
            var (previousHacker, previousHackerOwner) = currentHacker is not null
                ? (currentHacker.Archive(offsets), currentHackerProfile)
                : ReadCurrentHackerAtlas();
            var savedWorlds = launch.IsNew || currentOwner?.Slot == launch.Slot ? [] : states.List();
            var savedHacker = launch.IsNew ? [] : atlasStore.ListStates();
            var profile = ChooseAtlasProfile(launch, currentOwner, previousHackerOwner, savedWorlds, savedHacker);
            var restore = savedWorlds.FirstOrDefault(state => state.Profile == profile);
            var remapGameplay = currentOwner != profile;
            var adoptWorld = remapGameplay && !launch.IsNew && currentOwner is null && restore is null
                && GameplayWorldHasEvidence(world);
            var replacement = remapGameplay ? NewGameplayWorld("restored") : world;
            try
            {
                if (restore is not null)
                {
                    var saved = states.WorldPath(restore);
                    if (SaveProfileAtlas.Read(saved) != profile)
                        throw new InvalidDataException("The saved Gameplay Atlas belongs to a different playthrough.");
                    GameplayAtlasCapture.CopyWorld(GameplayWorldSource(saved), replacement, token);
                }
                else if (adoptWorld) GameplayAtlasCapture.CopyWorld(world, replacement, token);
                else Directory.CreateDirectory(replacement);
                if (remapGameplay) profile.Write(replacement);
                var gameplay = remapGameplay || currentGameplay is null ? CreateGameplayMap(replacement) : currentGameplay;

                var archive = previousHackerOwner == profile ? previousHacker : atlasStore.Read(profile);
                var restoreHacker = savedHacker.FirstOrDefault(state => state.Profile == profile);
                if (archive is null && restoreHacker is not null) archive = atlasStore.LoadState(restoreHacker);
                var adoptHacker = archive is null && !launch.IsNew && previousHackerOwner is null;
                if (adoptHacker) archive = previousHacker;
                var hacker = new HackerAtlasCapture(archive, AutoNavigationRunner.ReadHudStencil(options.SupportRoot));
                archive ??= hacker.Archive(new Dictionary<string, AtlasPoint>());
                var snapshot = hacker.Snapshot();

                if (remapGameplay && !adoptWorld && (currentOwner is not null || GameplayWorldHasEvidence(world)))
                {
                    states.Save(currentOwner?.Name ?? $"Atlas before {profile.Name}",
                        destination => GameplayAtlasCapture.CopyWorld(world, destination, token));
                }
                if (previousHackerOwner != profile && previousHacker is { Rooms.Count: > 0 } && !adoptHacker)
                {
                    if (previousHackerOwner is not null) atlasStore.Write(previousHackerOwner, previousHacker);
                    atlasStore.SaveState(previousHackerOwner?.Name ?? $"Atlas before {profile.Name}",
                        previousHackerOwner, previousHacker);
                }
                token.ThrowIfCancellationRequested();
                atlasStore.Write(profile, archive);
                if (remapGameplay) RememberGameplayWorld(replacement);
                return (profile, gameplay, hacker, archive.RoomOffsets, snapshot);
            }
            catch
            {
                if (remapGameplay)
                {
                    try { if (Directory.Exists(replacement)) Directory.Delete(replacement, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                throw;
            }
        }, token);

        gameplayGeneration++;
        InstallGameplayMap(result.gameplay);
        ReplaceAtlas(result.hacker, result.profile, result.RoomOffsets, result.snapshot, needsSave: false);
        savedAtlasRevision = atlasRevision;
        // Consume only matched frames arriving after the switch, never queued frames from the last room.
        atlasLastCapture = ControlClock();
        gameplayMapping = resumeGameplay;
        atlasLive = resumeHacker;
        Try(() => RememberTextProfile(result.profile));
        SelectGameTextProfile(result.profile);
        PresentGameText();
        SetStatus($"Gameplay and Hacker Atlases use {result.profile.Name}.");
    }

    private SaveProfileAtlas ChooseAtlasProfile(ProfileLaunch launch, SaveProfileAtlas? gameplay,
        SaveProfileAtlas? hacker, IReadOnlyList<AtlasSavedState> savedWorlds, IReadOnlyList<AtlasSavedState> savedHacker)
    {
        if (launch.IsNew) return new(launch.Slot, Guid.NewGuid());
        if (gameplay?.Slot == launch.Slot) return gameplay;
        return savedWorlds.FirstOrDefault(state => state.Profile?.Slot == launch.Slot)?.Profile
            ?? (hacker?.Slot == launch.Slot ? hacker : null)
            ?? savedHacker.FirstOrDefault(state => state.Profile?.Slot == launch.Slot)?.Profile
            ?? SaveProfileAtlas.Read(TextSlotDirectory(launch.Slot))
            ?? new(launch.Slot, Guid.NewGuid());
    }

    private (HackerAtlasArchive? Archive, SaveProfileAtlas? Profile) ReadCurrentHackerAtlas()
    {
        var profile = SaveProfileAtlas.Read(SelectedGameplayWorld());
        if (profile is not null && atlasStore.Read(profile) is { } archive) return (archive, profile);
        if (atlasStore.ReadActive() is { } legacy) return (legacy.Archive, legacy.Profile);
        return (null, profile);
    }

    private SaveProfileAtlas? ActiveHackerArchiveKey(SaveProfileAtlas? profile) =>
        profile is not null && profile == SaveProfileAtlas.Read(SelectedGameplayWorld()) ? profile : null;

    private void WriteCurrentHackerAtlas(HackerAtlasArchive archive, SaveProfileAtlas? profile)
    {
        if (ActiveHackerArchiveKey(profile) is { } key) atlasStore.Write(key, archive);
        else atlasStore.WriteActive(archive, profile);
    }
}
