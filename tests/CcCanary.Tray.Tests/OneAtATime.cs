// WPF fills shared tables the first time a piece of XAML is read, and that is not safe from two STA threads at once (seen as a KeyNotFoundException now and then).
// The programs have one screen thread, so the tests of the screens run one at a time.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
