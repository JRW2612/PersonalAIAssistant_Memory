using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using PersonalAIAssistant.Memory.Api.Controllers;
using PersonalAIAssistant.Memory.Api.DTOs;
using PersonalAIAssistant.Memory.Business.Commands;
using PersonalAIAssistant.Memory.Business.Queries;
using PersonalAIAssistant.Memory.Core.Domains.Enums;
using PersonalAIAssistant.Memory.Core.Models;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace PersonalAIAssistant.Memory.Tests.Controllers
{
    public class MemoriesControllerTests
    {
        private readonly Mock<IMediator> _mediatorMock;
        private readonly MemoriesController _controller;

        public MemoriesControllerTests()
        {
            _mediatorMock = new Mock<IMediator>();
            _controller = new MemoriesController(_mediatorMock.Object);

            var httpContext = new DefaultHttpContext();
            httpContext.Items["UserId"] = "test-user-123";
            _controller.ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            };
        }

        [Fact]
        public async Task AddMemory_ValidDto_ReturnsCreatedAtAction_WithCreateMemoryResponseDto()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            var dto = new CreateMemoryDto(
                RawText: "Remembering important architectural decisions.",
                Source: "User",
                Importance: MemoryImportance.High,
                Tags: new List<string> { "architecture", "csharp" },
                CorrelationId: "corr-001"
            );

            _mediatorMock
                .Setup(m => m.Send(It.Is<AddMemoryCommand>(c =>
                    c.RawText == dto.RawText &&
                    c.UserId == "test-user-123" &&
                    c.Source == "User" &&
                    c.Importance == MemoryImportance.High &&
                    c.CorrelationId == "corr-001"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memoryId);

            // Act
            var result = await _controller.AddMemory(dto, CancellationToken.None);

            // Assert
            var createdResult = result.Should().BeOfType<CreatedAtActionResult>().Subject;
            createdResult.ActionName.Should().Be(nameof(MemoriesController.GetMemoryById));
            createdResult.Value.Should().BeOfType<CreateMemoryResponseDto>();
            var responseDto = (CreateMemoryResponseDto)createdResult.Value!;
            responseDto.MemoryId.Should().Be(memoryId);
        }

        [Fact]
        public async Task SearchMemories_ValidQuery_ReturnsOk_WithFusedMemoryPrompt()
        {
            // Arrange
            var fusedPrompt = new FusedMemoryPrompt(
                SystemContext: "Context block...",
                Sources: new List<RetrievedMemory>()
            );

            _mediatorMock
                .Setup(m => m.Send(It.Is<RetrieveMemoriesQuery>(q =>
                    q.UserId == "test-user-123" &&
                    q.QueryText == "architectural decisions" &&
                    q.TopK == 5), It.IsAny<CancellationToken>()))
                .ReturnsAsync(fusedPrompt);

            // Act
            var result = await _controller.SearchMemories("architectural decisions", 5, CancellationToken.None);

            // Assert
            var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
            okResult.Value.Should().Be(fusedPrompt);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public async Task SearchMemories_EmptyOrWhitespaceQuery_ReturnsBadRequest(string? query)
        {
            var result = await _controller.SearchMemories(query!, 5, CancellationToken.None);

            result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task SearchMemories_TopKExceedsMax_ClampsTo50()
        {
            var fusedPrompt = new FusedMemoryPrompt("Context", new List<RetrievedMemory>());

            _mediatorMock
                .Setup(m => m.Send(It.Is<RetrieveMemoriesQuery>(q => q.TopK == 50), It.IsAny<CancellationToken>()))
                .ReturnsAsync(fusedPrompt);

            var result = await _controller.SearchMemories("valid query", 99999, CancellationToken.None);

            result.Should().BeOfType<OkObjectResult>();
            _mediatorMock.Verify(m => m.Send(It.Is<RetrieveMemoriesQuery>(q => q.TopK == 50), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task GetMemoryById_WhenFound_ReturnsStableDtoWithoutOwnershipOrProjectionFields()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            var memoryModel = new MemoryReadModel
            {
                MemoryId = memoryId,
                UserId = "test-user-123",
                TenantId = "tenant-internal",
                Summary = "Found memory",
                TokenCount = 3,
                Importance = MemoryImportance.High,
                CreatedAt = DateTime.UtcNow,
                Archived = false,
                Version = 12
            };

            _mediatorMock
                .Setup(m => m.Send(It.Is<GetMemoryByIdQuery>(q => q.MemoryId == memoryId && q.UserId == "test-user-123"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memoryModel);

            // Act
            var result = await _controller.GetMemoryById(memoryId, CancellationToken.None);

            // Assert
            var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
            var response = okResult.Value.Should().BeOfType<MemoryResponseDto>().Subject;
            response.MemoryId.Should().Be(memoryId);
            response.Summary.Should().Be("Found memory");
            response.TokenCount.Should().Be(3);
            response.Importance.Should().Be("High");
            response.Archived.Should().BeFalse();

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var propertyNames = json.RootElement.EnumerateObject().Select(property => property.Name).ToArray();
            propertyNames.Should().BeEquivalentTo("memoryId", "summary", "tokenCount", "importance", "createdAt", "archived");
            propertyNames.Should().NotContain("userId");
            propertyNames.Should().NotContain("tenantId");
            propertyNames.Should().NotContain("version");
        }

        [Fact]
        public async Task GetMemoryById_WhenNotFound_ReturnsNotFound()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            _mediatorMock
                .Setup(m => m.Send(It.Is<GetMemoryByIdQuery>(q => q.MemoryId == memoryId), It.IsAny<CancellationToken>()))
                .ReturnsAsync((MemoryReadModel?)null);

            // Act
            var result = await _controller.GetMemoryById(memoryId, CancellationToken.None);

            // Assert
            result.Should().BeOfType<NotFoundObjectResult>();
        }

        [Fact]
        public async Task UpdateMemory_ValidDto_ReturnsNoContent()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            var dto = new UpdateMemoryDto("Updated raw text content");

            _mediatorMock
                .Setup(m => m.Send(It.Is<UpdateMemoryCommand>(c =>
                    c.MemoryId == memoryId &&
                    c.UserId == "test-user-123" &&
                    c.UpdatedFields != null &&
                    c.UpdatedFields["RawText"] == "Updated raw text content"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memoryId);

            // Act
            var result = await _controller.UpdateMemory(memoryId, dto, CancellationToken.None);

            // Assert
            result.Should().BeOfType<NoContentResult>();
        }

        [Fact]
        public async Task DeleteMemory_ReturnsNoContent()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            _mediatorMock
                .Setup(m => m.Send(It.Is<DeleteMemoryCommand>(c =>
                    c.MemoryId == memoryId &&
                    c.UserId == "test-user-123" &&
                    c.Reason == "User requested deletion"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Unit.Value);

            // Act
            var result = await _controller.DeleteMemory(memoryId, null, CancellationToken.None);

            // Assert
            result.Should().BeOfType<NoContentResult>();
        }

        [Fact]
        public async Task CompressMemory_ValidDto_ReturnsOk_WithCompressMemoryResponseDto()
        {
            // Arrange
            var memoryId = Guid.NewGuid();
            var dto = new CompressRequestDto("Compressed summary", "gpt-4o-mini", 42);

            _mediatorMock
                .Setup(m => m.Send(It.Is<CompressMemoryCommand>(c =>
                    c.OriginalMemoryId == memoryId &&
                    c.CompressedText == dto.CompressedText &&
                    c.CompressionModel == "gpt-4o-mini" &&
                    c.TokenCount == 42 &&
                    c.UserId == "test-user-123"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memoryId);

            // Act
            var result = await _controller.CompressMemory(memoryId, dto, CancellationToken.None);

            // Assert
            var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
            okResult.Value.Should().BeOfType<CompressMemoryResponseDto>();
            var responseDto = (CompressMemoryResponseDto)okResult.Value!;
            responseDto.MemoryId.Should().Be(memoryId);
            responseDto.Status.Should().Be("Compressed");
        }

        [Fact]
        public async Task ConsolidateMemories_ValidDto_ReturnsOk_WithConsolidateMemoriesResponseDto()
        {
            // Arrange
            var newId = Guid.NewGuid();
            var sourceIds = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
            var dto = new ConsolidateRequestDto(
                MergedMemoryIds: sourceIds,
                ConsolidatedText: "Unified summary across multiple items.",
                ProvenanceLinks: new List<string> { "link-1", "link-2" }
            );

            _mediatorMock
                .Setup(m => m.Send(It.Is<ConsolidateMemoriesCommand>(c =>
                    c.MergedMemoryIds == sourceIds &&
                    c.ConsolidatedText == dto.ConsolidatedText &&
                    c.UserId == "test-user-123"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(newId);

            // Act
            var result = await _controller.ConsolidateMemories(dto, CancellationToken.None);

            // Assert
            var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
            okResult.Value.Should().BeOfType<ConsolidateMemoriesResponseDto>();
            var responseDto = (ConsolidateMemoriesResponseDto)okResult.Value!;
            responseDto.NewMemoryId.Should().Be(newId);
            responseDto.Status.Should().Be("Consolidated");
        }

        [Fact]
        public async Task AddVisualMemory_ValidDto_ReturnsCreatedAtAction_WithMemoryId()
        {
            var memoryId = Guid.NewGuid();
            var dto = new CreateVisualMemoryDto(
                Description: "Architecture whiteboard snapshot",
                ImageBase64: Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
                MimeType: "image/jpeg",
                Modality: VisualModality.WhiteboardDrawing,
                Importance: MemoryImportance.High
            );

            _mediatorMock
                .Setup(m => m.Send(It.Is<AddMemoryCommand>(c =>
                    c.RawText.Contains("WhiteboardDrawing") &&
                    c.UserId == "test-user-123" &&
                    c.Importance == MemoryImportance.High), It.IsAny<CancellationToken>()))
                .ReturnsAsync(memoryId);

            var result = await _controller.AddVisualMemory(dto, CancellationToken.None);

            var createdResult = result.Should().BeOfType<CreatedAtActionResult>().Subject;
            createdResult.ActionName.Should().Be(nameof(MemoriesController.GetMemoryById));
            var resp = createdResult.Value.Should().BeOfType<CreateMemoryResponseDto>().Subject;
            resp.MemoryId.Should().Be(memoryId);
        }

        [Fact]
        public async Task SearchVisualMemories_ValidDto_ReturnsOk_WithFusedMemoryPrompt()
        {
            var expectedPrompt = new FusedMemoryPrompt("Visual context retrieved", Array.Empty<RetrievedMemory>());
            var dto = new SearchVisualMemoryDto(
                QueryText: "Whiteboard design",
                ImageBase64: Convert.ToBase64String(new byte[] { 99, 100 }),
                MimeType: "image/png",
                Modality: VisualModality.WhiteboardDrawing,
                TopK: 3
            );

            _mediatorMock
                .Setup(m => m.Send(It.Is<RetrieveMemoriesQuery>(q =>
                    q.UserId == "test-user-123" &&
                    q.QueryText == "Whiteboard design" &&
                    q.TopK == 3 &&
                    q.VisualQuery != null), It.IsAny<CancellationToken>()))
                .ReturnsAsync(expectedPrompt);

            var result = await _controller.SearchVisualMemories(dto, CancellationToken.None);

            var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
            okResult.Value.Should().Be(expectedPrompt);
        }
    }
}
