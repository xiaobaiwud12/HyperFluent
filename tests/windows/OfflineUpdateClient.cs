using System.Net;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private static readonly HttpClient UpdateClient = new(new LabFeed());

    private sealed class LabFeed : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Environment.MachineName != "HF-LAB") throw new InvalidOperationException("Disposable VM required");
            string media = DriveInfo.GetDrives().Single(drive => drive.DriveType == DriveType.CDRom &&
                drive.IsReady && drive.VolumeLabel == "HFTEST").RootDirectory.FullName;
            string path = request.RequestUri!.AbsoluteUri switch
            {
                UpdateRelease.ReleaseApi + "latest" => @"C:\HyperFluentLab\release.json",
                UpdateRelease.ReleaseApi + "assets/1" => Path.Combine(media, "Candidate.msi"),
                UpdateRelease.ReleaseApi + "assets/2" => Path.Combine(media, "Candidate.zip"),
                _ => throw new InvalidOperationException("Unexpected release endpoint")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) });
        }
    }
}
