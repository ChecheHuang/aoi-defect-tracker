import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import { canImportAndReview } from './session'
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

// 檢視者直接輸入網址也進不了匯入頁（後端本來就會擋，這裡只是不讓他看到一個不能用的頁面）
router.beforeEach((to) => (to.path === '/import' && !canImportAndReview.value ? '/results' : true))

createApp(App).use(router).mount('#app')
