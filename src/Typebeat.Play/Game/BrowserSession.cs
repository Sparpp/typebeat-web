using System;
using System.Threading.Tasks;
using Newtonsoft.Json;
using osu.Framework.Bindables;

namespace typebeat.Game.Online.API
{
    /// <summary>
    /// Who is signed in on the website, which is who the game is signed in as. The page asks the site
    /// (wwwroot/session.js) and hands the answer over here, a token of the game's own; there is no
    /// password to type into the game, and nothing about the sign-in is stored with its settings.
    /// </summary>
    public sealed class BrowserSession : OAuthToken
    {
        [JsonProperty("user_id")]
        public long UserId;

        [JsonProperty("username")]
        public string Username = string.Empty;

        /// <summary>Why whoever is signed in on the site cannot be signed in here, if they cannot.</summary>
        [JsonProperty("error")]
        public string? Error;

        /// <summary>False for the answers that nobody is signed in on the site, or cannot be here.</summary>
        public bool SignedIn => !string.IsNullOrEmpty(AccessToken);

        /// <summary>The latest answer's <see cref="Error"/>, for the account panel to show.</summary>
        public static readonly Bindable<string?> Refusal = new Bindable<string?>();

        /// <summary>Asks the site for a new token, and returns once its answer is here (or could not be had).</summary>
        public static Func<Task> Renew = null!;

        /// <summary>Opens the site's sign-in page, or its sign-up page, which come back to the game.</summary>
        public static Action SignIn = null!;

        public static Action Register = null!;

        /// <summary>Signs out, of the game and of the site.</summary>
        public static Action SignOut = null!;

        private static BrowserSession? latest;

        /// <summary>The token of an answer the API has yet to take.</summary>
        public static string? PendingToken => latest?.AccessToken;

        /// <summary>The site's answer, as JSON. It is acted on by the API's own loop, see <see cref="Take"/>.</summary>
        public static void Set(string answer)
        {
            latest = JsonConvert.DeserializeObject<BrowserSession>(answer, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
            Refusal.Value = latest?.Error;
        }

        /// <summary>The answer that came since the last call, if one did.</summary>
        public static BrowserSession? Take()
        {
            var session = latest;
            latest = null;
            return session;
        }
    }
}
