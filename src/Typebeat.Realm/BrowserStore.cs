namespace Realms
{
    /// <summary>
    /// How the browser host persists the in-memory store between visits.
    /// </summary>
    public static class BrowserStore
    {
        /// <summary>
        /// Returns a previously saved snapshot for a database path, or null to start empty.
        /// </summary>
        public static Func<string, byte[]?>? Load;

        /// <summary>
        /// Called after each committed write with the database path and a function that serialises it.
        /// The host decides when to call the function (it may debounce several commits into one save).
        /// </summary>
        public static Action<string, Func<byte[]>>? Changed;
    }
}
