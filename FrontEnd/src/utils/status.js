const labels = {
    1: 'Pending',
    2: 'Pending HR',
    3: 'Approved',
    4: 'Rejected (Manager)',
    5: 'Rejected (HR)',
    6: 'Cancelled',
};

export const statusLabel = (statusID, fallback = 'Unknown') => labels[statusID] || fallback;

export const statusFilterOptions = (requests) => {
    const options = new Map();
    for (const request of requests) {
        const id = Number(request.statusID);
        if (Number.isInteger(id) && id > 0 && !options.has(id)) {
            options.set(id, { value: id, label: statusLabel(id, request.statusName || 'Unknown') });
        }
    }
    return [...options.values()].sort((a, b) => a.value - b.value);
};

export const matchesStatusFilter = (statusID, filter) => {
    if (filter === '' || filter == null) return true;
    const groups = { pending: [1, 2], approved: [3], rejected: [4, 5], cancelled: [6] };
    const group = groups[String(filter).toLowerCase()];
    if (group) return group.includes(Number(statusID));
    const id = Number(filter);
    return Number.isInteger(id) && id > 0 && Number(statusID) === id;
};

export const statusBadgeClass = (statusID) => {
    const classes = { 1: 'pending', 2: 'pending-hr', 3: 'approved', 4: 'rejected', 5: 'rejected', 6: 'cancelled' };
    return classes[statusID] ? `badge badge-${classes[statusID]}` : 'badge';
};

export const PRIORITY_LEVELS = ['Urgent', 'High Priority', 'Normal', 'Low Priority'];

export const priorityRank = (level) => {
    const ranks = {
        'Urgent': 1,
        'High Priority': 2,
        'Normal': 3,
        'Low Priority': 4,
    };
    return ranks[level] ?? 3;
};

export const priorityBadgeStyle = (level) => {
    switch (level) {
        case 'Urgent':
            return { backgroundColor: '#FEE2E2', color: '#991B1B', border: '1px solid #FCA5A5' };
        case 'High Priority':
            return { backgroundColor: '#FEF3C7', color: '#92400E', border: '1px solid #FCD34D' };
        case 'Low Priority':
            return { backgroundColor: '#F3F4F6', color: '#4B5563', border: '1px solid #D1D5DB' };
        case 'Normal':
        default:
            return { backgroundColor: '#DBEAFE', color: '#1E40AF', border: '1px solid #93C5FD' };
    }
};

export const compareRequestsByPriority = (a, b, sortBy = 'priority') => {
    const isPendingA = [1, 2].includes(a.statusID) ? 0 : 1;
    const isPendingB = [1, 2].includes(b.statusID) ? 0 : 1;
    if (isPendingA !== isPendingB) return isPendingA - isPendingB;

    if (sortBy === 'submissionDate') {
        const dateA = new Date(a.creationDate || 0).getTime();
        const dateB = new Date(b.creationDate || 0).getTime();
        if (dateA !== dateB) return dateA - dateB;
        return priorityRank(a.priorityLevel) - priorityRank(b.priorityLevel);
    }

    // Default: Urgent -> High Priority -> Normal -> Low Priority, then earliest submission date
    const rankDiff = priorityRank(a.priorityLevel) - priorityRank(b.priorityLevel);
    if (rankDiff !== 0) return rankDiff;

    const dateA = new Date(a.creationDate || 0).getTime();
    const dateB = new Date(b.creationDate || 0).getTime();
    if (dateA !== dateB) return dateA - dateB;

    return b.id - a.id;
};