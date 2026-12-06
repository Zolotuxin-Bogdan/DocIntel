using System.Net.Http.Headers;
using System.Net.Http.Json;
using DocIntel.Api.Documents;

namespace DocIntel.Api.Tests.Infrastructure;

public static class ApiClientExtensions
{
    private static readonly TimeSpan IngestionTimeout = TimeSpan.FromSeconds(30);

    public static async Task<HttpResponseMessage> UploadAsync(this HttpClient client, byte[] content, string fileName = "test.pdf")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", fileName);

        return await client.PostAsync("/documents", form, TestContext.Current.CancellationToken);
    }

    /// <summary>Uploads a PDF and waits until ingestion finishes; fails the test if it does not end up Ready.</summary>
    public static async Task<DocumentResponse> UploadReadyAsync(this HttpClient client, byte[] content, string fileName = "test.pdf")
    {
        var upload = await client.UploadAsync(content, fileName);
        upload.EnsureSuccessStatusCode();
        var created = await upload.Content.ReadFromJsonAsync<DocumentResponse>(TestContext.Current.CancellationToken);

        var final = await client.WaitForFinalStatusAsync(created!.Id);
        Assert.Equal("Ready", final.Status);
        return final;
    }

    public static async Task<DocumentResponse> WaitForFinalStatusAsync(this HttpClient client, Guid id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(IngestionTimeout);

        while (true)
        {
            var document = await client.GetFromJsonAsync<DocumentResponse>($"/documents/{id}", timeout.Token);
            if (document is { Status: "Ready" or "Failed" })
            {
                return document;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
        }
    }
}
