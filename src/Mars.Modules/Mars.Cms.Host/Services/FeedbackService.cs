using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Excel.Abstractions;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Mars.Server.Abstractions.Validators;

namespace Mars.Cms.Host.Services;

internal class FeedbackService : IFeedbackService
{
    private readonly IFeedbackRepository _feedbackRepository;
    private readonly IEventManager _eventManager;
    private readonly IExcelService _excelService;
    private readonly IValidatorFactory _validatorFactory;

    public FeedbackService(
        IFeedbackRepository feedbackRepository,
        IEventManager eventManager,
        IExcelService excelService,
        IValidatorFactory validatorFactory)
    {
        _feedbackRepository = feedbackRepository;
        _eventManager = eventManager;
        _excelService = excelService;
        _validatorFactory = validatorFactory;
    }

    public Task<FeedbackSummary?> Get(Guid id, CancellationToken cancellationToken)
        => _feedbackRepository.Get(id, cancellationToken);

    public Task<FeedbackDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => _feedbackRepository.GetDetail(id, cancellationToken);

    public Task<ListDataResult<FeedbackSummary>> List(ListFeedbackQuery query, CancellationToken cancellationToken)
        => _feedbackRepository.List(query, cancellationToken);

    public Task<PagingResult<FeedbackSummary>> ListTable(ListFeedbackQuery query, CancellationToken cancellationToken)
        => _feedbackRepository.ListTable(query, cancellationToken);

    public async Task<FeedbackDetail> Create(CreateFeedbackQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);

        var id = await _feedbackRepository.Create(query, cancellationToken);
        var created = (await GetDetail(id, cancellationToken))!;

        var payload = new ManagerEventPayload(_eventManager.Defaults.FeedbackAdd(), created);//TODO: сделать явный тип.
        _eventManager.TriggerEvent(payload);

        return created;
    }

    public async Task<FeedbackDetail> Update(UpdateFeedbackQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);

        await _feedbackRepository.Update(query, cancellationToken);
        var updated = (await GetDetail(query.Id, cancellationToken))!;

        var payload = new ManagerEventPayload(_eventManager.Defaults.FeedbackUpdate(), updated);
        _eventManager.TriggerEvent(payload);

        return updated;
    }

    public async Task<FeedbackDetail> MarkRead(Guid id, CancellationToken cancellationToken)
    {
        var changed = await _feedbackRepository.MarkRead(id, cancellationToken);
        var detail = (await GetDetail(id, cancellationToken))!;

        if (changed)
        {
            var payload = new ManagerEventPayload(_eventManager.Defaults.FeedbackRead(), detail);
            _eventManager.TriggerEvent(payload);
        }

        return detail;
    }

    public async Task<FeedbackSummary> Delete(Guid id, CancellationToken cancellationToken)
    {
        var post = await Get(id, cancellationToken) ?? throw new NotFoundException();

        await _feedbackRepository.Delete(id, cancellationToken);

        var payload = new ManagerEventPayload(_eventManager.Defaults.FeedbackDelete(), post);
        _eventManager.TriggerEvent(payload);
        return post;
    }

    public async Task<IReadOnlyCollection<FeedbackSummary>> DeleteMany(DeleteManyFeedbackQuery query, CancellationToken cancellationToken)
    {
        var feedbacks = await _feedbackRepository.ListAll(new() { Ids = query.Ids }, cancellationToken);

        await _feedbackRepository.DeleteMany(query, cancellationToken);

        foreach (var feedback in feedbacks)
        {
            var payload = new ManagerEventPayload(_eventManager.Defaults.FeedbackDelete(), feedback);
            _eventManager.TriggerEvent(payload);
        }
        return feedbacks;
    }

    public async Task ExcelFeedbackList(MemoryStream stream, CancellationToken cancellationToken)
    {
        var templateFile = Path.Combine(AppContext.BaseDirectory, "Res", "Excel", "Feedback", "feedback_list.xlsx");

        var feedbackList = await _feedbackRepository.ListAllDetail(new(), cancellationToken);

        _excelService.BuildExcelReport(templateFile, new FeedbacksExcelReportDto(feedbackList), stream);
    }

    internal class FeedbacksExcelReportDto
    {
        public string Title { get; set; } = "Письма";

        public IReadOnlyCollection<FeedbackDetail> Feedbacks { get; set; }

        public FeedbacksExcelReportDto(IReadOnlyCollection<FeedbackDetail> list)
        {
            Feedbacks = list;
        }
    }
}
