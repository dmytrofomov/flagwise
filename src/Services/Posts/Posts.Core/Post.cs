namespace Posts.Core;

public class Post
{
    public Guid Id { get; set; }
    public Guid AuthorId { get; set; }
    public required string Content { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
