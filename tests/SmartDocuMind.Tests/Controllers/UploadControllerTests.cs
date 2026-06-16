using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartDocuMind.Controllers;
using SmartDocuMind.Models;
using SmartDocuMind.Services;
using Xunit;

namespace SmartDocuMind.Tests.Controllers;

public class UploadControllerTests
{
    [Fact]
    public async Task UploadFileAsync_ReturnsBadRequest_WhenFileIsNull()
    {
        // Arrange
        var controller = CreateController();

        // Act
        var result = await controller.UploadFileAsync(null!);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("No file uploaded.", badRequest.Value);
    }

    [Fact]
    public async Task UploadFileAsync_ReturnsBadRequest_WhenFileExtensionIsNotSupported()
    {
        // Arrange
        var controller = CreateController();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("test content"));
        var file = new FormFile(stream, 0, stream.Length, "file", "resume.docx");

        // Act
        var result = await controller.UploadFileAsync(file);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Only PDF or TXT files are allowed.", badRequest.Value);
    }

    [Fact]
    public async Task UploadFileAsync_ReturnsOk_WhenTextFileIsValid()
    {
        // Arrange
        var fileProcessor = new Mock<IFileProcessor>();
        var chatMemoryService = new Mock<IChatMemoryService>();
        var content = "line 1\nline 2";

        fileProcessor
            .Setup(service => service.ExtractTextAsync(It.IsAny<string>()))
            .ReturnsAsync(content);
        fileProcessor
            .Setup(service => service.SplitIntoChunks(content, 2000))
            .Returns(["line 1", "line 2"]);
        fileProcessor
            .Setup(service => service.CountLines(content))
            .Returns(2);

        var controller = CreateController(fileProcessor, chatMemoryService);

        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        var file = new FormFile(stream, 0, stream.Length, "file", "notes.txt");

        // Act
        var result = await controller.UploadFileAsync(file);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result);
        var uploadResult = Assert.IsType<UploadResult>(okResult.Value);

        Assert.Equal("notes.txt", uploadResult.FileName);
        Assert.Equal(file.Length, uploadResult.FileSize);
        Assert.Equal(2, uploadResult.Lines);
        Assert.Equal(content, uploadResult.Preview);
        Assert.False(string.IsNullOrWhiteSpace(uploadResult.FileId));
    }

    [Fact]
    public async Task UploadFileAsync_ReturnsBadRequest_WhenFileIsEmpty()
    {
        // Arrange
        var controller = CreateController();
        using var stream = new MemoryStream();
        var file = new FormFile(stream, 0, 0, "file", "empty.txt");

        // Act
        var result = await controller.UploadFileAsync(file);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("No file uploaded.", badRequest.Value);
    }

    [Fact]
    public async Task UploadFileAsync_CallsSaveFileChunks_WhenTextFileIsValid()
    {
        // Arrange
        var fileProcessor = new Mock<IFileProcessor>();
        var chatMemoryService = new Mock<IChatMemoryService>();
        var content = "line 1\nline 2";
        var chunks = new List<string> { "line 1", "line 2" };

        fileProcessor
            .Setup(service => service.ExtractTextAsync(It.IsAny<string>()))
            .ReturnsAsync(content);
        fileProcessor
            .Setup(service => service.SplitIntoChunks(content, 2000))
            .Returns(chunks);
        fileProcessor
            .Setup(service => service.CountLines(content))
            .Returns(2);

        var controller = CreateController(fileProcessor, chatMemoryService);
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        var file = new FormFile(stream, 0, stream.Length, "file", "notes.txt");

        // Act
        await controller.UploadFileAsync(file);

        // Assert
        chatMemoryService.Verify(
            service => service.SaveFileChunks(
                It.IsAny<string>(),
                It.Is<List<string>>(savedChunks => savedChunks.SequenceEqual(chunks))),
            Times.Once);
    }

    [Fact]
    public async Task UploadFileAsync_ReturnsBadRequest_WhenFileProcessingFails()
    {
        // Arrange
        var fileProcessor = new Mock<IFileProcessor>();
        var chatMemoryService = new Mock<IChatMemoryService>();

        fileProcessor
            .Setup(service => service.ExtractTextAsync(It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("Unable to read file."));

        var controller = CreateController(fileProcessor, chatMemoryService);
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));
        var file = new FormFile(stream, 0, stream.Length, "file", "notes.txt");

        // Act
        var result = await controller.UploadFileAsync(file);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("Error processing file: Unable to read file.", badRequest.Value);
    }

    [Fact]
    public async Task AskQuestionStreamAsync_WritesBadRequest_WhenFileIdIsMissing()
    {
        // Arrange
        var controller = CreateController();
        var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Response.Body = responseBody;

        // Act
        await controller.AskQuestionStreamAsync(new QuestionRequest
        {
            FileId = "",
            Question = "What is this document about?"
        });

        // Assert
        Assert.Equal(StatusCodes.Status400BadRequest, controller.Response.StatusCode);
        Assert.Equal("FileId is required.", ReadBody(responseBody));
    }

    [Fact]
    public async Task AskQuestionStreamAsync_WritesNotFound_WhenFileIdDoesNotExist()
    {
        // Arrange
        var chatMemoryService = new Mock<IChatMemoryService>();
        chatMemoryService
            .Setup(service => service.GetFileChunks("missing-file"))
            .Returns([]);

        var controller = CreateController(chatMemoryService: chatMemoryService);
        var responseBody = new MemoryStream();
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.Response.Body = responseBody;

        // Act
        await controller.AskQuestionStreamAsync(new QuestionRequest
        {
            FileId = "missing-file",
            Question = "Summarize this file"
        });

        // Assert
        Assert.Equal(StatusCodes.Status404NotFound, controller.Response.StatusCode);
        Assert.Equal("File not found.", ReadBody(responseBody));
    }

    private static UploadController CreateController(
        Mock<IFileProcessor>? fileProcessor = null,
        Mock<IChatMemoryService>? chatMemoryService = null,
        IEnumerable<IAIService>? aiServices = null)
    {
        return new UploadController(
            fileProcessor?.Object ?? Mock.Of<IFileProcessor>(),
            chatMemoryService?.Object ?? Mock.Of<IChatMemoryService>(),
            aiServices ?? []);
    }

    private static string ReadBody(MemoryStream stream)
    {
        stream.Position = 0;
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
