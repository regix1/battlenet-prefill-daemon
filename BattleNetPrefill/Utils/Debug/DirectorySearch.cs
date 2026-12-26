namespace BattleNetPrefill.Utils.Debug
{
    public static class DirectorySearch
    {
        /// <summary>
        /// Searches upwards for the first .sln file that is found.  Will likely be the .sln for the current project.
        /// </summary>
        /// <returns>DirectoryInfo for the .sln containing folder.</returns>
        public static DirectoryInfo TryGetSolutionDirectory()
        {
            var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (directory != null && !directory.GetFiles("*.sln").Any())
            {
                directory = directory.Parent;
            }
            return directory;
        }
    }
}