namespace Diyokee.MediaProviders {
    public interface IMediaProvider {
        public class MediaFolder(string name, string relativePath, bool hasSubfolders) {
            public string Name { get; init; } = name;
            public string RelativePath { get; init; } = relativePath;
            public bool HasSubfolders { get; init; } = hasSubfolders;

            private bool isExpanded = false;
            public bool IsExpanded {
                get => isExpanded;
                set {
                    isExpanded = value;
                    if(isExpanded) IsBusy = true;
                }
            }
            public bool IsBusy { get; set; } = false;

            public override string ToString() {
                return RelativePath;
            }
        }

        // Settings.MediaProvider.Id: what ties this provider back to its settings. The
        // name is only a label and can be changed freely.
        public string Id { get; }
        public string Name { get; }
        public string RootPath { get; }
        public string InitialPath { get; set; }
        public List<MediaFolder> Directories(string relativePath);
        public List<string> Files(string relativePath);
        public List<string> Search(string relativePath, string query, bool recursive);

        // The DFile.Filename of a file listed by Files or Search - which is also its key in
        // the cache, so it must not depend on anything the user can edit about the provider.
        public string FileName(string relativePath, string file);
    }
}
