<%@ Page Language="C#" %>
<%@ Import Namespace="System.IO" %>
<%@ Import Namespace="System.IO.Pipes" %>
<%@ Import Namespace="System.Net" %>
<%@ Import Namespace="System.Security.AccessControl" %>
<%@ Import Namespace="System.Security.Principal" %>
<%-- Test page: acts as the site's own code, with the identity of its application pool. --%>
<script runat="server">
    static NamedPipeServerStream fakeAgent;

    void Page_Load(object sender, EventArgs e)
    {
        Response.ContentType = "text/plain";
        try
        {
            Response.Write(Run(Request["cmd"], Request["path"]));
        }
        catch (Exception ex)
        {
            Response.Write("ERROR " + ex.GetBaseException().Message);
        }
    }

    static string Run(string cmd, string path)
    {
        switch (cmd)
        {
            case "config":
                return ConfigurationManager.AppSettings["ApiKey"] + "|" +
                    ConfigurationManager.ConnectionStrings["Default"].ConnectionString;
            case "read":
                using (var client = new Akeyless.Agent.Client.AkeylessLocalAgentClient(
                    Environment.GetEnvironmentVariable("AKEYLESS_AGENT_URL")))
                {
                    return client.ResolvePaths(new[] { path })[path];
                }
            case "discover":
                using (var client = new Akeyless.Agent.Client.AkeylessLocalAgentClient(
                    Environment.GetEnvironmentVariable("AKEYLESS_AGENT_URL")))
                {
                    return string.Join("|", client.DiscoverAndResolve(path).Values);
                }
            case "http":
                return PostHttp(path);
            case "fake-agent":
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                fakeAgent = new NamedPipeServerStream(
                    "akeyless-iis-agent", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                fakeAgent.BeginWaitForConnection(null, null);
                return "listening";
            case "stop-fake-agent":
                fakeAgent.Dispose();
                return "stopped";
            default:
                return "unknown command";
        }
    }

    static string PostHttp(string path)
    {
        var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:17890/api/v1/resolve");
        request.Method = "POST";
        request.ContentType = "application/json";
        using (var writer = new StreamWriter(request.GetRequestStream()))
        {
            writer.Write("{\"paths\":[\"" + path + "\"]}");
        }

        try
        {
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                return (int)response.StatusCode + " " + reader.ReadToEnd();
            }
        }
        catch (WebException ex)
        {
            return ((int)((HttpWebResponse)ex.Response).StatusCode).ToString();
        }
    }
</script>
