using System.Threading.Tasks;
using Newtonsoft.Json;

namespace hub
{
    namespace wx
    {
        public class Code2Session
        {
            // No field may be `required`: error responses only carry errcode/errmsg and
            // unionid is only present when the account is bound, otherwise Newtonsoft
            // throws JsonSerializationException instead of returning a usable result.
            [JsonProperty("openid")] public string OpenId = string.Empty;
            [JsonProperty("session_key")] public string SessionKey = string.Empty;
            [JsonProperty("unionid")] public string? Unionid;
            [JsonProperty("errcode")] public int ErrCode;
            [JsonProperty("errmsg")] public string ErrMsg = string.Empty;
        }

        public class WxSdk
        {
            // Never log the raw url/response: they carry the app secret and session_key.
            private static readonly System.Text.RegularExpressions.Regex SecretMask =
                new("(secret=)[^&]*", System.Text.RegularExpressions.RegexOptions.Compiled);
            private static readonly System.Text.RegularExpressions.Regex SessionKeyMask =
                new("(\"session_key\"\\s*:\\s*\")[^\"]*", System.Text.RegularExpressions.RegexOptions.Compiled);

            public static async ValueTask<Code2Session?> Code2Session(string appid, string secret, string code)
            {
                try
                {
                    var url = $"https://api.weixin.qq.com/sns/jscode2session?" +
                              $"appid={appid}&secret={secret}&js_code={code}&grant_type=authorization_code";
                    Log.Trace("on_player_login:{0}", SecretMask.Replace(url, "$1***"));
                    using var result = await HttpClientWrapper.GetRspAsync(url);
                    if (result.StatusCode == System.Net.HttpStatusCode.OK)
                    {
                        var ret = await result.Content.ReadAsStringAsync();
                        Log.Trace("jscode2session:{0}", SessionKeyMask.Replace(ret, "$1***\""));
                        var retObj = Newtonsoft.Json.JsonConvert.DeserializeObject<Code2Session>(ret);
                        if (retObj != null && retObj.ErrCode == 0 && !string.IsNullOrEmpty(retObj.OpenId))
                        {
                            retObj.OpenId = $"wx_{retObj.OpenId}";
                        }
                        return retObj;
                    }
                }
                catch (System.Exception ex)
                {
                    Log.Err($"{ex}");
                    throw;
                }

                return null;
            }
        }
    }
}
