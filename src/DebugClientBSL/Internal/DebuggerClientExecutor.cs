using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using com.github.yukon39.DebugBSL.Client.Data;
using com.github.yukon39.DebugBSL.data;
using com.github.yukon39.DebugBSL.data.core;
using com.github.yukon39.DebugBSL.debugger.debugRDBGRequestResponse;

namespace com.github.yukon39.DebugBSL.Client.Internal
{
    public class DebuggerClientExecutor
    {
        private static readonly TimeSpan PollBodyTimeout = TimeSpan.FromSeconds(120);

        private readonly HttpClient Client;
        private readonly Uri RootUrl;

        private DebuggerClientExecutor(Uri rootUrl, HttpClient client)
        {
            Client = client;
            RootUrl = rootUrl;
        }

        public static DebuggerClientExecutor Create(Uri rootUrl)
        {
            var httpClient = new HttpClient();
            ConfigureHttpClient(httpClient);
            return new DebuggerClientExecutor(rootUrl, httpClient);
        }

        public static DebuggerClientExecutor Create(Uri rootUrl, HttpClient httpClient) =>
            new DebuggerClientExecutor(rootUrl, httpClient);

        public static void ConfigureHttpClient(HttpClient client)
        {
            var requestHeaders = client.DefaultRequestHeaders;
            requestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
            requestHeaders.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

            client.Timeout = TimeSpan.FromSeconds(15);
        }

        public Task<T> ExecuteAsync<T>(IRDBGRequest request, RequestParameters parameters) where T : IRDBGResponse =>
            ExecuteAsync<T>(request, parameters, readPollBodySeparately: false, CancellationToken.None);

        internal Task<T> ExecutePollAsync<T>(IRDBGRequest request, RequestParameters parameters, CancellationToken cancellationToken)
            where T : IRDBGResponse => ExecuteAsync<T>(request, parameters, readPollBodySeparately: true, cancellationToken);

        private async Task<T> ExecuteAsync<T>(IRDBGRequest request, RequestParameters parameters,
            bool readPollBodySeparately, CancellationToken cancellationToken) where T : IRDBGResponse
        {
            var requestUrl = parameters.RequestUrl(RootUrl);

            var requestContent = DebuggerXmlSerializer.Serialize(request);

            var responseContent = await HttpResponseContent(requestUrl, requestContent,
                readPollBodySeparately, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(responseContent))
                return Activator.CreateInstance<T>();

            return DebuggerXmlSerializer.Deserialize<T>(responseContent);
        }

        private async Task<string> HttpResponseContent(Uri requestUrl, string requestContent,
            bool readPollBodySeparately, CancellationToken cancellationToken)
        {

            var content = new StringContent(requestContent, Encoding.UTF8, "application/xml");

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, requestUrl);
            httpRequest.Content = content;
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
            httpRequest.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));

            var completion = readPollBodySeparately ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var httpResponse = await Client.SendAsync(httpRequest, completion, cancellationToken).ConfigureAwait(false);

            var responseContent = readPollBodySeparately
                ? await ReadPollBodyAsync(httpResponse.Content, cancellationToken).ConfigureAwait(false)
                : await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (httpResponse.IsSuccessStatusCode)
            {
                return responseContent;
            }
            else
            {
                GenericException exception;
                string description;

                exception = DebuggerXmlSerializer.TryDeserialize<VRSException>(responseContent);
                exception ??= DebuggerXmlSerializer.TryDeserialize<GenericException>(responseContent);

                if (exception is null)
                {
                    description = responseContent;
                }
                else
                {
                    description = ErrorProcessingManager.BriefErrorDescription(exception);
                }

                throw new Exception(description);
            }
        }

        private async Task<string> ReadPollBodyAsync(HttpContent content, CancellationToken cancellationToken)
        {
            using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyDeadline.CancelAfter(PollBodyTimeout);
            return await content.ReadAsStringAsync(bodyDeadline.Token).ConfigureAwait(false);
        }
    }
}
