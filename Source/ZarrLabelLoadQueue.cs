using BioLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BioGTK
{
    // Requests and their results are published on the owning viewer's GTK thread.
    internal sealed class ZarrLabelLoadQueue(Func<Action, Task> dispatch)
    {
        internal const uint StatusDelayMilliseconds = 500;

        private sealed record Request(string Source)
        {
            public long StartedAt { get; } = Stopwatch.GetTimestamp();
            public CancellationTokenSource Cancellation { get; } = new();
            public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Dictionary<BioImage, Request> pending = new();
        private readonly Dictionary<BioImage, (string Source, Task Completion)> failed = new();
        private bool closed;

        internal Task? GetPending(BioImage image) => pending.GetValueOrDefault(image)?.Completion.Task;

        internal (string Source, Task Completion)? GetFailure(BioImage image) =>
            failed.TryGetValue(image, out var failure) ? failure : null;

        internal string DescribeStatus(BioImage image, long timestamp)
        {
            if (failed.ContainsKey(image))
                return "Zarr labels failed to load";
            return pending.TryGetValue(image, out var request) &&
                Stopwatch.GetElapsedTime(request.StartedAt, timestamp).TotalMilliseconds >= StatusDelayMilliseconds
                    ? "Loading Zarr labels…" : string.Empty;
        }

        internal Task Start(BioImage image, string source, Func<CancellationToken, Task<List<ROI>>> load,
            Func<List<ROI>, bool> publish)
        {
            if (closed)
                return Task.FromCanceled(new CancellationToken(canceled: true));
            if (pending.TryGetValue(image, out var existing) && existing.Source == source)
                return existing.Completion.Task;

            Cancel(image);
            var request = new Request(source);
            pending.Add(image, request);
            _ = RunAsync(image, request, load, publish);
            return request.Completion.Task;
        }

        internal void Cancel(BioImage image)
        {
            failed.Remove(image);
            if (!pending.Remove(image, out var request))
                return;
            request.Cancellation.Cancel();
            request.Completion.TrySetCanceled(request.Cancellation.Token);
        }

        internal void Close()
        {
            closed = true;
            failed.Clear();
            foreach (var image in new List<BioImage>(pending.Keys))
                Cancel(image);
        }

        private async Task RunAsync(BioImage image, Request request, Func<CancellationToken, Task<List<ROI>>> load,
            Func<List<ROI>, bool> publish)
        {
            var token = request.Cancellation.Token;
            List<ROI>? labels = null;
            Exception? failure = null;
            try
            {
                labels = await Task.Run(() => load(token), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            try
            {
                await dispatch(() =>
                {
                    if (!pending.TryGetValue(image, out var current) || !ReferenceEquals(current, request))
                        return;

                    pending.Remove(image);
                    if (token.IsCancellationRequested)
                        request.Completion.TrySetCanceled(token);
                    else if (failure != null)
                    {
                        // A store can cancel its own operation when a request times out.
                        var error = failure is OperationCanceledException
                            ? new IOException("The Zarr label read was interrupted.", failure)
                            : failure;
                        failed[image] = (request.Source, request.Completion.Task);
                        request.Completion.TrySetException(error);
                    }
                    else if (labels != null && publish(labels))
                    {
                        labels = null;
                        request.Completion.TrySetResult();
                    }
                    else
                        request.Completion.TrySetCanceled();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                request.Completion.TrySetException(ex);
            }
            finally
            {
                if (labels != null)
                    foreach (var label in labels)
                        label.Dispose();
                request.Cancellation.Dispose();
            }
        }
    }
}
