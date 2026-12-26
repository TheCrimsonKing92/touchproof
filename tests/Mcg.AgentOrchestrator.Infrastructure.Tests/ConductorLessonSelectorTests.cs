using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorLessonSelectorTests
{
    [Xunit.Fact]
    public void Selects_newest_matching_active_lessons_once_and_caps_count()
    {
        using var store = new ConductorLessonTestStore();
        store.Add("retired", ["author"], retire: true);
        store.Add("other", ["steward"]);
        for (var index = 0; index < 7; index++)
            store.Add($"matching-{index}", ["author", "author:runtime"], minute: index);

        var result = new ConductorLessonSelector(store.Path)
            .Select(ConductorLessonSelector.AuthorTags(" Runtime "));

        Xunit.Assert.Equal(5, result.Lessons.Count);
        Xunit.Assert.Equal(2, result.Omitted);
        Xunit.Assert.Equal("matching-6", result.Lessons[0].Id);
        Xunit.Assert.DoesNotContain(result.Lessons, lesson => lesson.Id is "retired" or "other");
        Xunit.Assert.Contains("(truncated: 2 more matching lessons omitted)",
            ConductorLessonSelector.Render(result));
    }

    [Xunit.Fact]
    public void Oversize_newest_lesson_is_kept_with_bounded_entry()
    {
        using var store = new ConductorLessonTestStore();
        store.Add("older", ["steward"]);
        store.Add("newest", ["steward"], minute: 1, rule: new string('x', 2000));

        var result = new ConductorLessonSelector(store.Path).Select(["steward"]);

        Xunit.Assert.Equal("newest", Xunit.Assert.Single(result.Lessons).Id);
        Xunit.Assert.Equal(ConductorLessonSelector.MaxCharacters, result.Entries[0].Length);
        Xunit.Assert.EndsWith("…", result.Entries[0]);
        Xunit.Assert.Equal(1, result.Omitted);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void Missing_or_unreadable_store_returns_empty_and_one_note(bool unreadable)
    {
        using var store = new ConductorLessonTestStore();
        if (unreadable) File.WriteAllText(store.Path, "not a SQLite database");
        var notes = new List<string>();

        var result = new ConductorLessonSelector(store.Path, notes.Add).Select(["author"]);

        Xunit.Assert.Empty(result.Lessons);
        Xunit.Assert.Equal("none", ConductorLessonSelector.Render(result));
        Xunit.Assert.Single(notes);
    }

    [Xunit.Fact]
    public void Unversioned_store_returns_empty_and_unreadable_note_without_writing()
    {
        using var store = new ConductorLessonTestStore();
        store.Add("legacy", ["author"]);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = store.Path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE store_schema_versions";
            command.ExecuteNonQuery();
        }
        var bytes = File.ReadAllBytes(store.Path);
        var modified = File.GetLastWriteTimeUtc(store.Path);
        var notes = new List<string>();

        var result = new ConductorLessonSelector(store.Path, notes.Add).Select(["author"]);

        Xunit.Assert.Empty(result.Lessons);
        Xunit.Assert.Equal("none", ConductorLessonSelector.Render(result));
        Xunit.Assert.Equal("operator lessons store unreadable: InvalidOperationException", Xunit.Assert.Single(notes));
        Xunit.Assert.Equal(bytes, File.ReadAllBytes(store.Path));
        Xunit.Assert.Equal(modified, File.GetLastWriteTimeUtc(store.Path));
    }
}
