import apiClient from './api.js';
import { fetchAllPages } from './paged.js';

const payloadForRequest = (data) => {
    if (!data.medicalDocuments?.length) return data;
    const form = new FormData();
    Object.entries(data).forEach(([key, value]) => {
        if (key === 'medicalDocuments') {
            value.forEach((file) => form.append('MedicalDocuments', file));
        } else if (value !== null && value !== undefined && value !== '') {
            form.append(key, value);
        }
    });
    return form;
};

const hasMedicalDocuments = (data) => Boolean(data.medicalDocuments?.length);

export const requestService = {
    getAllRequests: async () => {
        return fetchAllPages((page, pageSize) => apiClient.get('/transactions/all', {
            params: { page, pageSize }
        }).then(response => response.data));
    },

    getMyRequests: async () => {
        return fetchAllPages((page, pageSize) => apiClient.get('/transactions/my-requests', {
            params: { page, pageSize }
        }).then(response => response.data));
    },

    getTeamRequests: async () => {
        return fetchAllPages((page, pageSize) => apiClient.get('/transactions/my-team-requests', {
            params: { page, pageSize }
        }).then(response => response.data));
    },

    checkOverlap: async ({ startDate, endDate, excludeTransactionId = null }, { signal } = {}) => {
        const response = await apiClient.post(
            '/transactions/check-overlap',
            { startDate, endDate, excludeTransactionId },
            signal ? { signal } : undefined
        );
        return response.data;
    },

    create: async (requestData) => {
        const response = await apiClient.post(
            hasMedicalDocuments(requestData) ? '/transactions/with-documents' : '/transactions',
            payloadForRequest(requestData)
        );
        return response.data;
    },

    update: async (id, requestData) => {
        const response = await apiClient.put(
            hasMedicalDocuments(requestData) ? `/transactions/${id}/with-documents` : `/transactions/${id}`,
            payloadForRequest(requestData)
        );
        return response.data;
    },

    cancel: async (id) => {
        const response = await apiClient.post(`/transactions/${id}/cancel`);
        return response.data;
    },

    approve: async (id, responseMessage = '') => {
        const response = await apiClient.post(`/transactions/${id}/approve`, { responseMessage });
        return response.data;
    },

    reject: async (id, reason) => {
        const response = await apiClient.post(`/transactions/${id}/reject`, { responseMessage: reason });
        return response.data;
    },

    setPriority: async (id, priorityLevel, reason) => {
        const response = await apiClient.post(`/transactions/${id}/priority`, {
            priorityLevel,
            reason
        });
        return response.data;
    },

    getMedicalDocuments: async (id) => {
        const response = await apiClient.get(`/transactions/${id}/medical-documents`);
        return response.data;
    },

    downloadMedicalDocument: async (requestId, medicalDocument) => {
        const response = await apiClient.get(
            `/transactions/${requestId}/medical-documents/${medicalDocument.id}`, { responseType: 'blob' }
        );
        const url = URL.createObjectURL(response.data);
        const link = document.createElement('a');
        link.href = url;
        link.download = medicalDocument.originalName;
        link.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
    },
};

export default requestService;