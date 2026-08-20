using System.Collections;
using Newtonsoft.Json;

namespace hub
{
    namespace dy
    {
        public class Code2Session
        {
            // No field may be `required`: anonymous_openid (and other fields) are absent
            // for non-anonymous sessions, otherwise Newtonsoft throws
            // JsonSerializationException instead of returning a usable result.
            [JsonProperty("error")] public long Error;
            [JsonProperty("session_key")] public string SessionKey = string.Empty;
            [JsonProperty("openid")] public string OpenId = string.Empty;
            [JsonProperty("anonymous_openid")] public string AnonymousOpenId = string.Empty;
        }

        public class Code2SessionEx : System.Exception
        {
            [JsonProperty("error")] public long Error;
            [JsonProperty("errcode")] public long ErrCode;
            [JsonProperty("errmsg")] public string ErrMsg = string.Empty;
            [JsonProperty("message")] public string Message1 = string.Empty;
        }

        public class DySdk
        {
            // Never log the raw url/response: they carry the app secret and session_key.
            private static readonly System.Text.RegularExpressions.Regex SecretMask =
                new("(secret=)[^&]*", System.Text.RegularExpressions.RegexOptions.Compiled);
            private static readonly System.Text.RegularExpressions.Regex SessionKeyMask =
                new("(\"session_key\"\\s*:\\s*\")[^\"]*", System.Text.RegularExpressions.RegexOptions.Compiled);

            public static async ValueTask<Code2Session?> Code2Session(string appid, string secret, string code,
                string anonymousOpenId)
            {
                try
                {
                    string url = string.IsNullOrEmpty(anonymousOpenId)
                        ? $"https://minigame.zijieapi.com/mgplatform/api/apps/jscode2session?appid={appid}&secret={secret}&code={code}"
                        : $"https://minigame.zijieapi.com/mgplatform/api/apps/jscode2session?appid={appid}&secret={secret}&code={code}&anonymous_code={anonymousOpenId}";
                    Log.Trace("on_player_login:{0}", SecretMask.Replace(url, "$1***"));
                    using var result = await HttpClientWrapper.GetRspAsync(url);
                    if (result.StatusCode == System.Net.HttpStatusCode.OK)
                    {
                        var ret = await result.Content.ReadAsStringAsync();
                        Log.Trace("jscode2session:{0}", SessionKeyMask.Replace(ret, "$1***\""));

                        var err = (long)0;
                        var jsonObj = Newtonsoft.Json.JsonConvert.DeserializeObject<Hashtable>(ret);
                        if (jsonObj != null && jsonObj.ContainsKey("error"))
                        {
                            var errObj = jsonObj["error"];
                            if (errObj != null)
                            {
                                try
                                {
                                    err = Convert.ToInt64(errObj, System.Globalization.CultureInfo.InvariantCulture);
                                }
                                catch (Exception)
                                {
                                    // Unknown error payload shape: treat it as a generic failure.
                                    err = -1;
                                }
                            }
                        }

                        if (err == 0)
                        {
                            var retObj = Newtonsoft.Json.JsonConvert.DeserializeObject<Code2Session>(ret);
                            if (retObj != null)
                            {
                                if (!string.IsNullOrEmpty(retObj.OpenId))
                                {
                                    retObj.OpenId = $"dy_{retObj.OpenId}";
                                }
                                if (!string.IsNullOrEmpty(retObj.AnonymousOpenId))
                                {
                                    retObj.AnonymousOpenId = $"dy_{retObj.AnonymousOpenId}";
                                }
                                return retObj;
                            }
                        }
                        else
                        {
                            var ex = Newtonsoft.Json.JsonConvert.DeserializeObject<Code2SessionEx>(ret);
                            if (ex != null)
                            {
                                throw ex;
                            }

                            throw new Code2SessionEx()
                            {
                                Error = err,
                                ErrMsg = $"douyin jscode2session failed with error {err}"
                            };
                        }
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