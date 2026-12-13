import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', redirect: '/results' },
    { path: '/import', component: () => import('./views/ImportView.vue') },
    { path: '/results', component: () => import('./views/ResultsView.vue') },
    { path: '/report', component: () => import('./views/ReportView.vue') },
  ],
})

createApp(App).use(router).mount('#app')
