// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace VectorTilesApi.Tests;

/// <summary>Waits for a condition that the code under test makes true, failing after a deadline.</summary>
public static class TestWait
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);

    public static Task UntilAsync(Func<bool> condition, string what, int seconds = 15) =>
        UntilAsync(() => Task.FromResult(condition()), what, seconds);

    public static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 15)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var timer = new PeriodicTimer(Poll);
        while (!await condition())
        {
            try
            {
                await timer.WaitForNextTickAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Waited {seconds} s for {what}.");
            }
        }
    }
}
