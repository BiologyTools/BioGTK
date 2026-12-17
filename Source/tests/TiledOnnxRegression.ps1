$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path $PSScriptRoot -Parent
$assets = Get-Content (Join-Path $sourceRoot '../obj/project.assets.json') -Raw | ConvertFrom-Json
$package = $assets.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'Microsoft.ML.OnnxRuntime/*' } | Select-Object -First 1
if (!$package) { throw 'Restore BioGTK before running this check.' }
$version = $package.Split('/')[1]
$projectDir = Join-Path ([IO.Path]::GetTempPath()) ('BioGTK-onnx-' + [Guid]::NewGuid())
New-Item -ItemType Directory -Path $projectDir | Out-Null
$project = Join-Path $projectDir 'TiledOnnxRegression.csproj'
$example = Join-Path $sourceRoot 'ML/examples/intensity-mask.onnx'
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><PackageReference Include="Microsoft.ML.OnnxRuntime" Version="$version" /></ItemGroup>
</Project>
"@ | Set-Content $project
Copy-Item -LiteralPath (Join-Path $sourceRoot 'ML/TiledOnnxInference.cs') -Destination $projectDir
@'
using BioGTK.ML;
using Microsoft.ML.OnnxRuntime;

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

// ONNX Identity, float32 [1,3,7,11], opset 13. The returned scores are the input pixels.
byte[] model = Convert.FromBase64String("CAg6WwoQCgF4EgF5IghJZGVudGl0eRINdGlsZV9pZGVudGl0eVobCgF4EhYKFAgBEhAKAggBCgIIAwoCCAcKAggLYhsKAXkSFgoUCAESEAoCCAEKAggDCgIIBwoCCAtCAhAN");
using var session = new InferenceSession(model);
const int width = 25, height = 13;
var region = new InferenceRegion(3, 0, 22, 13);
var settings = new TiledOnnxSettings(256, 2, true, 1, 0.5f);
var progress = new List<(int Done, int Total)>();
int reads = 0;
bool sawPaddedTile = false;
static bool Foreground(int x, int y) => (2 * x + 3 * y) % 7 < 2;

Task ReadTile(InferenceTile tile, int channels, float[] destination, CancellationToken token)
{
    reads++;
    var area = tile.Source;
    Check(channels == 3 && tile.Width == 11 && tile.Height == 7, "The model's fixed input shape was ignored.");
    Check(area.X >= 0 && area.Y >= 0 && area.Right <= width && area.Bottom <= height, "A read crossed the slide boundary.");
    sawPaddedTile |= tile.OffsetY > 0 || area.Width < tile.Width || area.Height < tile.Height;
    for (int y = 0; y < area.Height; y++)
    for (int x = 0; x < area.Width; x++)
    {
        int i = tile.InputOffset(y, x);
        destination[i] = 1;
        destination[tile.PlaneSize + i] = Foreground(area.X + x, area.Y + y) ? 0.5f : 0.49f;
        destination[2 * tile.PlaneSize + i] = 0;
    }
    return Task.CompletedTask;
}

var result = await TiledOnnxInference.RunAsync(session, region, width, height, settings, ReadTile,
    (done, total) => progress.Add((done, total)), CancellationToken.None);
var expected = Enumerable.Range(0, region.Width * region.Height).Select(i =>
    Foreground(i % region.Width + region.X, i / region.Width + region.Y) ? byte.MaxValue : (byte)0).ToArray();
Check(result.Mask.SequenceEqual(expected), "Mask pixels shifted, overlapped, used the wrong channel, or missed the threshold boundary.");
Check(result.ForegroundPixels == expected.Count(value => value != 0) && result.OutputName == "y", "Incorrect output metadata.");
Check(reads > 1 && sawPaddedTile, "The test did not cover multiple tiles and padding.");
Check(progress.SequenceEqual(Enumerable.Range(0, reads + 1).Select(done => (done, reads))), "Incorrect progress totals.");

using var cancellation = new CancellationTokenSource();
reads = 0;
try
{
    await TiledOnnxInference.RunAsync(session, region, width, height, settings, ReadTile,
        (done, _) => { if (done == 1) cancellation.Cancel(); }, cancellation.Token);
    throw new Exception("Inference completed after cancellation.");
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
Check(reads == 1, "A second tile was read after cancellation.");

try
{
    await TiledOnnxInference.RunAsync(session, region, width, height, settings with { OutputChannel = 3 },
        ReadTile, (_, _) => { }, CancellationToken.None);
    throw new Exception("Inference accepted an out-of-range model output channel.");
}
catch (NotSupportedException) { }
Check(reads == 1, "Tiles were read for an unsupported output channel.");

// Test the same model linked in AdvancedSetup.md, including the dark-pixel walkthrough.
using var exampleSession = new InferenceSession(args[0]);
Task ReadIntensityTile(InferenceTile tile, int channels, float[] pixels, CancellationToken token)
{
    Check(channels == 1 && tile.Width == 16 && tile.Height == 16, "The model's dynamic input size was ignored.");
    var area = tile.Source;
    for (int y = 0; y < area.Height; y++)
    for (int x = 0; x < area.Width; x++)
        pixels[tile.InputOffset(y, x)] = Foreground(area.X + x, area.Y + y) ? 0.75f : 0.875f;
    return Task.CompletedTask;
}

var exampleSettings = settings with { DynamicTileSize = 16, OutputChannel = 1, Threshold = 0.25f };
var dark = await TiledOnnxInference.RunAsync(exampleSession, region, width, height, exampleSettings,
    ReadIntensityTile, (_, _) => { }, CancellationToken.None);
Check(dark.Mask.SequenceEqual(expected), "The example's dark channel selected the wrong pixels.");
var bright = await TiledOnnxInference.RunAsync(exampleSession, region, width, height,
    exampleSettings with { OutputChannel = 0, Threshold = 0.875f }, ReadIntensityTile, (_, _) => { }, CancellationToken.None);
Check(bright.Mask.SequenceEqual(expected.Select(value => (byte)(255 - value))),
    "The example's bright channel selected the wrong pixels.");
Console.WriteLine("Passed tiled ONNX checks for alignment, channels, threshold, progress, padding, cancellation, and the documented example model.");
'@ | Set-Content (Join-Path $projectDir 'Program.cs')

dotnet restore $project --source $projectDir --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Offline regression project restore failed.' }
dotnet run --project $project --no-restore --verbosity quiet -- $example
if ($LASTEXITCODE -ne 0) { throw 'Tiled ONNX regression checks failed.' }
